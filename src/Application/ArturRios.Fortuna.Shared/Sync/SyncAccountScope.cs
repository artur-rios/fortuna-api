namespace ArturRios.Fortuna.Shared.Sync;

/// <summary>
///     The account a background job writes for, outside any request: the journal locks its counter when the job's
///     transactions start, so a job takes the counter lock before any other row lock, as a request does. The scope
///     flows with the asynchronous calls inside it; leaving it puts back the outer one.
/// </summary>
public static class SyncAccountScope
{
    private static readonly AsyncLocal<SyncRequest?> Ambient = new();

    public static SyncRequest? Current => Ambient.Value;

    /// <summary>Enters the account of the profile whose public id is <paramref name="accountId" />.</summary>
    public static IDisposable Enter(Guid accountId) => Enter(new SyncRequest { AccountId = accountId });

    /// <summary>Enters the account of the user <paramref name="userId" />.</summary>
    public static IDisposable Enter(long userId) => Enter(new SyncRequest { UserId = userId });

    private static IDisposable Enter(SyncRequest request)
    {
        var outer = Ambient.Value;
        Ambient.Value = request;

        return new Exit(outer);
    }

    private sealed class Exit(SyncRequest? outer) : IDisposable
    {
        private bool left;

        public void Dispose()
        {
            if (left)
            {
                return;
            }

            Ambient.Value = outer;
            left = true;
        }
    }
}
