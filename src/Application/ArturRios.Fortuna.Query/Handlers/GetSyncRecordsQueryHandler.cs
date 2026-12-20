using ArturRios.Fortuna.Query.Input;
using ArturRios.Fortuna.Query.Output;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Sync;
using ArturRios.Fortuna.Shared.Users;
using ArturRios.Mediator.Query.Interfaces;
using ArturRios.Output;

namespace ArturRios.Fortuna.Query.Handlers;

/// <summary>
///     Answers UC-94: the current state and version of each record asked for, the ones the acting user's account does
///     not hold (another user's included) answered as purged (FR-ID-08). No id, an id that is not a GUID, or more than
///     500 of them, are refused as invalid input (the contract's <c>invalid-cursor</c>).
/// </summary>
public sealed class GetSyncRecordsQueryHandler(ICurrentProfileResolver profiles, ISyncFeedReader feed)
    : IQueryHandlerAsync<GetSyncRecordsQuery, SyncRecordsQueryOutput>
{
    public const int MaximumIds = 500;

    public async Task<DataOutput<SyncRecordsQueryOutput?>> HandleAsync(
        GetSyncRecordsQuery query,
        CancellationToken cancellationToken = default)
    {
        var profile = await profiles.ResolveAsync();
        if (profile is null)
        {
            return DataOutput<SyncRecordsQueryOutput?>.New.WithError(UserProfileMessages.ProfileNotFound);
        }

        var parts = string.IsNullOrEmpty(query.Ids) ? [] : query.Ids.Split(',');
        var ids = new List<Guid>(parts.Length);
        foreach (var part in parts)
        {
            if (!Guid.TryParse(part, out var id))
            {
                break;
            }

            ids.Add(id);
        }

        if (parts.Length is 0 or > MaximumIds || ids.Count != parts.Length)
        {
            return DataOutput<SyncRecordsQueryOutput?>.New.WithError(SyncMessages.InvalidCursor);
        }

        var records = await feed.ReadRecordsAsync(profile.Id, ids, cancellationToken);

        return DataOutput<SyncRecordsQueryOutput?>.New.WithData(new SyncRecordsQueryOutput
        {
            Records = records.Select(SyncChangeOutput.From).ToList()
        });
    }
}
