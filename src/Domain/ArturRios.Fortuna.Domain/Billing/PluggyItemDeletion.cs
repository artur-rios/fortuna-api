using ArturRios.Fortuna.Domain.Guards;

namespace ArturRios.Fortuna.Domain.Billing;

/// <summary>A Pluggy item whose deletion is owed, retried until it completes.</summary>
public sealed class PluggyItemDeletion
{
    private PluggyItemDeletion()
    {
    }

    public PluggyItemDeletion(string externalReference, DateTimeOffset requestedAt)
    {
        ExternalReference = BoundedText.Required(externalReference, 200, nameof(externalReference));
        RequestedAt = requestedAt;
    }

    public long Id { get; private set; }
    public string ExternalReference { get; private set; } = string.Empty;
    public DateTimeOffset RequestedAt { get; private set; }
    public DateTimeOffset? CompletedAt { get; private set; }
    public int Attempts { get; private set; }

    public void Failed() => Attempts++;

    public void Completed(DateTimeOffset completedAt) => CompletedAt = completedAt;
}
