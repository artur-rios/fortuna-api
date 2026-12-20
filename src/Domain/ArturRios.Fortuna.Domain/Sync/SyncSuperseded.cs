using ArturRios.Fortuna.Domain.Guards;

namespace ArturRios.Fortuna.Domain.Sync;

/// <summary>A device id the server replaced by its own, kept with the replay that carried it.</summary>
public sealed class SyncSuperseded
{
    private SyncSuperseded()
    {
    }

    public SyncSuperseded(long userId, string replayId, Guid deviceId, Guid serverId, DateTimeOffset createdAt)
    {
        if (userId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(userId));
        }

        UserId = userId;
        ReplayId = BoundedText.Required(replayId, 36, nameof(replayId));
        DeviceId = deviceId;
        ServerId = serverId;
        CreatedAt = createdAt;
    }

    public long Id { get; private set; }
    public long UserId { get; private set; }
    public string ReplayId { get; private set; } = string.Empty;
    public Guid DeviceId { get; private set; }
    public Guid ServerId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
}
