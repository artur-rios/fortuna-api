using System.Collections.Concurrent;
using ArturRios.Fortuna.Shared.Billing;

namespace ArturRios.Fortuna.WebApi.Tests.Billing;

/// <summary>Records the billing emails instead of handing them to Hermes; accepts them unless told otherwise.</summary>
public sealed class FakeBillingEmailSender : IBillingEmailSender
{
    private readonly ConcurrentQueue<(string Kind, string To, DateTimeOffset DeletesAt)> _sent = new();

    public bool Available { get; set; } = true;

    public IReadOnlyCollection<(string Kind, string To, DateTimeOffset DeletesAt)> Sent => _sent;

    public Task<bool> SendEndedAsync(string to, string displayName, DateTimeOffset deletesAt, CancellationToken ct) =>
        Send("ended", to, deletesAt);

    public Task<bool> SendWarningAsync(string to, string displayName, DateTimeOffset deletesAt, CancellationToken ct) =>
        Send("warning", to, deletesAt);

    private Task<bool> Send(string kind, string to, DateTimeOffset deletesAt)
    {
        if (Available)
        {
            _sent.Enqueue((kind, to, deletesAt));
        }

        return Task.FromResult(Available);
    }
}

/// <summary>Records the Pluggy item deletions asked for; each is gone unless told otherwise.</summary>
public sealed class FakePluggyItemGateway : IPluggyItemGateway
{
    private readonly ConcurrentQueue<string> _deleted = new();

    public bool Available { get; set; } = true;

    public IReadOnlyCollection<string> Deleted => _deleted;

    public Task<bool> DeleteAsync(string itemId, CancellationToken cancellationToken)
    {
        _deleted.Enqueue(itemId);

        return Task.FromResult(Available);
    }
}
