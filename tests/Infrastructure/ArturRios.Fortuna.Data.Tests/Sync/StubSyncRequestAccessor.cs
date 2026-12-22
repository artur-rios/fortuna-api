using ArturRios.Fortuna.Shared.Sync;

namespace ArturRios.Fortuna.Data.Tests.Sync;

/// <summary>
///     The request state a test sets, per asynchronous flow (so parallel writers each keep their own); without one,
///     the ambient <see cref="SyncAccountScope" /> of a job, as the API's accessor does outside a request.
/// </summary>
internal sealed class StubSyncRequestAccessor : ISyncRequestAccessor
{
    private readonly AsyncLocal<SyncRequest?> request = new();

    public SyncRequest? Request
    {
        get => request.Value;
        set => request.Value = value;
    }

    public SyncRequest? Current => Request ?? SyncAccountScope.Current;
}
