using System.Net;
using ArturRios.Fortuna.WebApi.Configuration;
using ArturRios.Fortuna.WebApi.Security;
using ArturRios.Util.Test.Attributes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace ArturRios.Fortuna.WebApi.Tests;

// Who the API believes its caller is: the rate limits partition on it, the logs name it, and it is the address named
// to Heimdall with the caller key (HeimdallCallerHeadersHandler). The rules are heimdall-api's and moneta-api's. The
// host below runs the pipeline's forwarded-headers step (UseFortunaForwardedHeaders) with the options Fortuna applies,
// behind one step that stamps the address a real connection would carry (the in-memory server has none).
public sealed class ForwardedVisitorTests
{
    private const string Traefik = "172.18.0.2";
    private const string DockerNetworks = "172.16.0.0/12";
    private const string Caller = "203.0.113.7";
    private const string OtherVisitor = "203.0.113.8";
    private const string Forged = "198.51.100.1";

    // Inside one of the ranges Cloudflare publishes: the connection Traefik saw behind the proxy.
    private const string CloudflareEdge = "172.70.1.1";

    [UnitFact]
    public async Task GivenCloudflareNotDeclared_WhenTraefikForwardsTwoEntries_ThenTheEdgeIsTheClient()
    {
        await using var app = await StartAsync(behindCloudflare: false, remoteAddress: Traefik);

        var client = await GetClientAsync(app, $"{Caller}, {CloudflareEdge}");

        Assert.Equal(CloudflareEdge, client);
    }

    [UnitFact]
    public async Task GivenCloudflareInFront_WhenTraefikForwardsAVisitor_ThenTheVisitorIsTheClient()
    {
        await using var app = await StartAsync(behindCloudflare: true, remoteAddress: Traefik);

        var client = await GetClientAsync(app, $"{Caller}, {CloudflareEdge}");

        Assert.Equal(Caller, client);
    }

    [UnitFact]
    public async Task GivenCloudflareInFront_WhenTheVisitorForgedAnEntry_ThenTheForgedEntryIsNotTheClient()
    {
        // Cloudflare appends the visitor after whatever the visitor sent.
        await using var app = await StartAsync(behindCloudflare: true, remoteAddress: Traefik);

        var client = await GetClientAsync(app, $"{Forged}, {Caller}, {CloudflareEdge}");

        Assert.Equal(Caller, client);
    }

    [UnitFact]
    public async Task GivenCloudflareInFront_WhenTwoVisitorsShareAnEdge_ThenEachIsItsOwnClient()
    {
        await using var app = await StartAsync(behindCloudflare: true, remoteAddress: Traefik);

        var first = await GetClientAsync(app, $"{Caller}, {CloudflareEdge}");
        var second = await GetClientAsync(app, $"{OtherVisitor}, {CloudflareEdge}");

        Assert.Equal(Caller, first);
        Assert.Equal(OtherVisitor, second);
    }

    [UnitFact]
    public async Task GivenCloudflareInFront_WhenAClientReachesTraefikDirectly_ThenTheClientIsCounted()
    {
        // From outside Cloudflare's ranges Traefik writes the connection's address alone.
        await using var app = await StartAsync(behindCloudflare: true, remoteAddress: Traefik);

        var client = await GetClientAsync(app, Caller);

        Assert.Equal(Caller, client);
    }

    [UnitFact]
    public async Task GivenCloudflareInFront_WhenAnUntrustedConnectionSendsEntries_ThenTheyAreIgnored()
    {
        await using var app = await StartAsync(behindCloudflare: true, remoteAddress: Caller);

        var client = await GetClientAsync(app, $"{Forged}, {OtherVisitor}, {CloudflareEdge}");

        Assert.Equal(Caller, client);
    }

    private static async Task<string> GetClientAsync(WebApplication app, string forwardedFor)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/client");
        request.Headers.Add("X-Forwarded-For", forwardedFor);

        var response = await app.GetTestClient().SendAsync(request);

        return await response.Content.ReadAsStringAsync();
    }

    private static async Task<WebApplication> StartAsync(bool behindCloudflare, string remoteAddress)
    {
        var parsed = FortunaOptions.Parse(FortunaOptionsForwardingTests.Settings(
            ("FORTUNA_FORWARDED_KNOWN_NETWORKS", DockerNetworks),
            ("FORTUNA_CLOUDFLARE_PROXIED", behindCloudflare ? "true" : "false")).GetValueOrDefault);
        Assert.True(parsed.IsValid, string.Join("; ", parsed.Errors));
        var options = parsed.Options;

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.Configure<ForwardedHeadersOptions>(forwarded => ForwardedHeadersSetup.Configure(forwarded, options));

        var app = builder.Build();

        app.Use((context, next) =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Parse(remoteAddress);

            return next(context);
        });
        app.UseFortunaForwardedHeaders(options);
        app.MapGet("/client", (HttpContext context) => context.Connection.RemoteIpAddress?.ToString());

        await app.StartAsync();

        return app;
    }
}
