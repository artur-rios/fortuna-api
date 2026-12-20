using ArturRios.Fortuna.Query.Input;
using ArturRios.Fortuna.Query.Output;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Fortuna.Shared.Users;
using ArturRios.Mediator.Query.Interfaces;
using ArturRios.Output;

namespace ArturRios.Fortuna.Query.Handlers;

/// <summary>
///     Answers UC-93: a page of the acting user's change feed after a cursor, or from the start when none is given.
///     The first page of a read from the start is never refused as expired (R18): it starts before every row the
///     account still has. Only that page: it answers an ordinary cursor, and the next page, read from it, is refused
///     as expired like any other when a tombstone clean-up removed rows after it in between. A cursor that is
///     malformed or another account's, and a limit outside 1 to 1,000, are refused as an invalid cursor; a cursor a
///     removed tombstone came after, as expired.
/// </summary>
public sealed class GetSyncChangesQueryHandler(ICurrentProfileResolver profiles, ISyncFeedReader feed)
    : IQueryHandlerAsync<GetSyncChangesQuery, SyncChangesQueryOutput>
{
    public const int DefaultLimit = 500;
    public const int MaximumLimit = 1000;

    public async Task<DataOutput<SyncChangesQueryOutput?>> HandleAsync(
        GetSyncChangesQuery query,
        CancellationToken cancellationToken = default)
    {
        var profile = await profiles.ResolveAsync();
        if (profile is null)
        {
            return DataOutput<SyncChangesQueryOutput?>.New.WithError(UserProfileMessages.ProfileNotFound);
        }

        var limit = query.Limit ?? DefaultLimit;
        var after = SyncCursor.Start(profile.Id);
        if (limit is < 1 or > MaximumLimit ||
            (query.After is not null &&
             (!SyncCursor.TryDecode(query.After, out after) || after.AccountId != profile.Id)))
        {
            return DataOutput<SyncChangesQueryOutput?>.New.WithError(SyncMessages.InvalidCursor);
        }

        var page = await feed.ReadChangesAsync(profile.Id, after, limit, cancellationToken);
        if (page.Expired && query.After is not null)
        {
            return DataOutput<SyncChangesQueryOutput?>.New.WithError(SyncMessages.CursorExpired);
        }

        return DataOutput<SyncChangesQueryOutput?>.New.WithData(new SyncChangesQueryOutput
        {
            Changes = page.Changes.Select(SyncChangeOutput.From).ToList(),
            Rates = page.Rates.Select(SyncRateOutput.From).ToList(),
            Cursor = page.Cursor.Encode(),
            HasMore = page.HasMore
        });
    }
}
