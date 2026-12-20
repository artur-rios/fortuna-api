using ArturRios.Fortuna.Domain.Guards;

namespace ArturRios.Fortuna.Domain.Sync;

/// <summary>The answer to a replayed request, kept so a second delivery gets the first one's answer.</summary>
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

    public void Complete(int status, string? headersJson, byte[]? body, DateTimeOffset completedAt)
    {
        Status = status;
        HeadersJson = headersJson;
        Body = body;
        CompletedAt = completedAt;
    }
}
