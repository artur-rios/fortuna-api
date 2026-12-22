namespace ArturRios.Fortuna.Shared.Sync;

/// <summary>
///     The sync state of the work running now: the request's (created on its first read), else the ambient
///     <see cref="SyncAccountScope.Current" /> of a background job; null when neither (start-up, the rate job).
/// </summary>
public interface ISyncRequestAccessor
{
    SyncRequest? Current { get; }
}
