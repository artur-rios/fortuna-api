using ArturRios.Fortuna.Domain.Guards;

namespace ArturRios.Fortuna.Domain.Sync;

/// <summary>
///     The journal row of one synced record: the last change made to it, with the account sequence it got.
///     A <see langword="null" /> user is the exchange-rate journal, which has no owner.
/// </summary>
public sealed class SyncChange
{
    private SyncChange()
    {
    }

    public SyncChange(
        long? userId,
        string resource,
        Guid publicId,
        long sequence,
        SyncChangeKind kind,
        string? replayId,
        DateTimeOffset changedAt)
    {
        if (userId is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(userId));
        }

        if (publicId == Guid.Empty)
        {
            throw new ArgumentException("A record id is required.", nameof(publicId));
        }

        if (sequence <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sequence));
        }

        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind));
        }

        UserId = userId;
        Resource = BoundedText.Required(resource, 50, nameof(resource));
        PublicId = publicId;
        Sequence = sequence;
        Kind = kind;
        ReplayId = replayId;
        ChangedAt = changedAt;
    }

    public long Id { get; private set; }
    public long? UserId { get; private set; }
    public string Resource { get; private set; } = string.Empty;
    public Guid PublicId { get; private set; }
    public long Sequence { get; private set; }
    public SyncChangeKind Kind { get; private set; }
    public string? ReplayId { get; private set; }
    public DateTimeOffset ChangedAt { get; private set; }
}
