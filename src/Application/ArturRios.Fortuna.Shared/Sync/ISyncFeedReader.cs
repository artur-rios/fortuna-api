using System.Text.Json.Nodes;
using ArturRios.Fortuna.Domain.Currencies;
using ArturRios.Fortuna.Domain.Sync;

namespace ArturRios.Fortuna.Shared.Sync;

/// <summary>
///     Reads an account's change feed (UC-93) and the current state of chosen records (UC-94), each record in the
///     personal-data archive's record format. PostgreSQL only: it is read with sync on.
/// </summary>
public interface ISyncFeedReader
{
    /// <summary>
    ///     Up to <paramref name="limit" /> of the account's journal rows after <paramref name="after" />'s account
    ///     sequence, in sequence order, then up to <paramref name="limit" /> exchange-rate rows after its rate sequence,
    ///     with the cursor that follows them. <see cref="SyncFeedPage.Expired" /> says a tombstone the cursor came before
    ///     was removed; the page is read all the same.
    /// </summary>
    Task<SyncFeedPage> ReadChangesAsync(Guid accountId, SyncCursor after, int limit, CancellationToken cancellationToken);

    /// <summary>
    ///     One entry per id, in the order given, a repeated id each time: an upsert at its version (0 when never
    ///     journaled) for a record the account holds, a purge with version 0 and no resource for any other id (FR-ID-08).
    /// </summary>
    Task<IReadOnlyList<SyncRecordChange>> ReadRecordsAsync(
        Guid accountId,
        IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken);

    /// <summary>The account's cursor now, and its account sequence.</summary>
    Task<(SyncCursor Cursor, long Sequence)> CurrentAsync(Guid accountId, CancellationToken cancellationToken);
}

/// <summary>One page of an account's feed.</summary>
public sealed record SyncFeedPage(
    IReadOnlyList<SyncRecordChange> Changes,
    IReadOnlyList<SyncRateChange> Rates,
    SyncCursor Cursor,
    bool HasMore,
    bool Expired);

/// <summary>
///     One record's entry: its journal sequence, resource, public id, kind and version, and for an upsert its record.
/// </summary>
public sealed record SyncRecordChange(
    long Sequence,
    string? Resource,
    Guid Id,
    SyncChangeKind Kind,
    long Version,
    JsonObject? Record);

/// <summary>An exchange rate the feed carries, keyed by its first four fields.</summary>
public sealed record SyncRateChange(
    string BaseCurrency,
    string QuoteCurrency,
    DateOnly RateDate,
    ExchangeRateSource Source,
    decimal Rate);
