using ArturRios.Fortuna.WebApi.Configuration;
using Microsoft.AspNetCore.HttpOverrides;

namespace ArturRios.Fortuna.WebApi.Security;

/// <summary>
/// Trusts <c>X-Forwarded-For</c>/<c>X-Forwarded-Proto</c> only from the configured reverse
/// proxies. Without it every request behind a proxy carries the proxy's address, so the per-client
/// rate limiter would put all callers in one partition and lock everyone out together.
/// </summary>
/// <remarks>
/// Behind Cloudflare (<c>FORTUNA_CLOUDFLARE_PROXIED</c>) the entry Traefik vouches for is an edge address unrelated
/// visitors share. Traefik keeps the header only from Cloudflare's ranges, and Cloudflare appends the visitor to
/// whatever the visitor sent, so the header reads <c>[forged,] visitor, edge</c>: <see cref="KeepOnlyTheVisitor" />
/// leaves the visitor alone in it before the middleware reads it. From anywhere else Traefik writes the connection's
/// address alone, one entry, which is left as it is; and from a connection that is not a trusted proxy the middleware
/// ignores the header whatever it holds. The rules are heimdall-api's, moneta-api's and mosaic-api's.
/// </remarks>
public static class ForwardedHeadersSetup
{
    public static void Configure(ForwardedHeadersOptions forwarded, FortunaOptions options)
    {
        forwarded.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;

        // The loopback defaults stay trusted, so a proxy on the same host keeps working unconfigured.
        foreach (var network in options.ForwardedKnownNetworks)
        {
            forwarded.KnownIPNetworks.Add(network);
        }

        foreach (var proxy in options.ForwardedKnownProxies)
        {
            forwarded.KnownProxies.Add(proxy);
        }
    }

    /// <summary>
    /// Applies the forwarded headers, behind Cloudflare after reducing <c>X-Forwarded-For</c> to the visitor.
    /// </summary>
    public static IApplicationBuilder UseFortunaForwardedHeaders(this IApplicationBuilder app, FortunaOptions options)
    {
        if (options.BehindCloudflare)
        {
            app.Use((context, next) =>
            {
                KeepOnlyTheVisitor(context.Request.Headers);

                return next(context);
            });
        }

        return app.UseForwardedHeaders();
    }

    /// <summary>
    /// Reduces <c>X-Forwarded-For</c> to the entry Cloudflare appended, the one before the address Traefik saw. A
    /// header of one entry did not come through Cloudflare and is left as it is. Everything further left came from the
    /// visitor, so it is removed.
    /// </summary>
    public static void KeepOnlyTheVisitor(IHeaderDictionary headers)
    {
        var entries = headers.GetCommaSeparatedValues(ForwardedHeadersDefaults.XForwardedForHeaderName);

        if (entries.Length > 1)
        {
            headers[ForwardedHeadersDefaults.XForwardedForHeaderName] = entries[^2];
        }
    }
}
