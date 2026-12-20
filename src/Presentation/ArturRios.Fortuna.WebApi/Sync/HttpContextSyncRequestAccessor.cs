using ArturRios.Fortuna.Shared.Sync;

namespace ArturRios.Fortuna.WebApi.Sync;

/// <summary>
///     The request's sync state, kept in <see cref="HttpContext.Items" /> and created on first read; outside a request
///     (a background job, a purge) the ambient <see cref="SyncAccountScope" />, and null when neither (start-up, the
///     rate job).
/// </summary>
public sealed class HttpContextSyncRequestAccessor(IHttpContextAccessor http) : ISyncRequestAccessor
{
    public const string ItemKey = "fortuna.sync";

    public SyncRequest? Current
    {
        get
        {
            if (http.HttpContext is not { } context)
            {
                return SyncAccountScope.Current;
            }

            if (context.Items.TryGetValue(ItemKey, out var stored) && stored is SyncRequest request)
            {
                return request;
            }

            request = new SyncRequest();
            context.Items[ItemKey] = request;

            return request;
        }
    }
}
