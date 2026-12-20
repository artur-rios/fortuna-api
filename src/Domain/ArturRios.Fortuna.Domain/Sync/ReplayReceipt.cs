using ArturRios.Fortuna.Domain.Guards;

namespace ArturRios.Fortuna.Domain.Sync;

/// <summary>
///     The answer to a replayed request, kept so a second delivery gets the first one's answer. A claim is completed by
///     the receipt store's single upsert (<c>EfReplayReceiptStore.CompleteAsync</c>), never through this entity.
/// </summary>
public sealed class ReplayReceipt
{
    private ReplayReceipt()
    {
    }

    public ReplayReceipt(long userId, string replayId, DateTimeOffset createdAt)
    {
        if (userId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(userId));
        }

        UserId = userId;
        ReplayId = BoundedText.Required(replayId, 36, nameof(replayId));
        CreatedAt = createdAt;
    }

    public long Id { get; private set; }
    public long UserId { get; private set; }
    public string ReplayId { get; private set; } = string.Empty;

    /// <summary>The response status; <see langword="null" /> while the request is claimed and not yet answered.</summary>
    public int? Status { get; private set; }

    public string? HeadersJson { get; private set; }
    public byte[]? Body { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? CompletedAt { get; private set; }
}
