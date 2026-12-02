using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using ArturRios.Fortuna.Integration.Security;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Security;
using ArturRios.Fortuna.WebApi.Security;
using ArturRios.Util.Test.Attributes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Serilog;
using Serilog.AspNetCore;
using Serilog.Core;
using Serilog.Events;
using Serilog.Extensions.Logging;

namespace ArturRios.Fortuna.WebApi.Tests;

/// <summary>
///     The whole path to Heimdall and back, with only the network replaced: the app's own pipeline,
///     forwarded-headers handling, typed client, caller headers handler and gateway, against a fake
///     Heimdall that answers as the real one does.
/// </summary>
public sealed class HeimdallRelayEndToEndTests
{
    private const string CallerKey = "caller-key-with-at-least-32-characters-0123";
    private const string Proxy = "10.1.2.3";
    private const string EndUser = "203.0.113.50";
    private const string DefaultHeimdallBaseUrl = "https://heimdall.example.test/";
    private static readonly Guid ConfiguredScope = Guid.Parse("00000000-0000-0000-0000-000000000076");
    private static readonly Guid OtherScope = Guid.Parse("11111111-2222-3333-4444-555555555555");

    [FunctionalFact]
    public async Task GivenACallerKeyBehindATrustedProxy_WhenHeimdallRateLimits_ThenTheUserIsNamedAndTheWaitRelayed()
    {
        // Given — Heimdall's limiter refuses, as it answers: its envelope and a Retry-After.
        var heimdall = new FakeHeimdall(() =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent(
                    "{\"data\":null,\"messages\":[],\"errors\":[\"Too many requests.\"],\"success\":false}",
                    Encoding.UTF8,
                    "application/json")
            };
            response.Headers.TryAddWithoutValidation("Retry-After", "42");

            return response;
        });
        await using var factory = CreateFactory(heimdall, CallerKey);
        using var client = factory.CreateClient();

        // When — the request reaches Fortuna through its reverse proxy, which names the end user.
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
        {
            Content = JsonContent.Create(new { email = "user@example.test", password = "secret-in-transit" })
        };
        request.Headers.Add("X-Forwarded-For", EndUser);
        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        // Then — Heimdall was told whose request it was, by the address forwarded-headers resolved…
        Assert.Equal([CallerKey], heimdall.Values(HeimdallCallerHeadersHandler.CallerKeyHeader));
        Assert.Equal([EndUser], heimdall.Values(HeimdallCallerHeadersHandler.ClientAddressHeader));
        // …and the client got Heimdall's refusal as Heimdall gave it.
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(42), response.Headers.RetryAfter?.Delta);
        Assert.Contains("\"errors\":[\"Too many requests.\"]", body, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-in-transit", body, StringComparison.Ordinal);
    }

    [FunctionalFact]
    public async Task GivenNoCallerKey_WhenHeimdallAnswersConflict_ThenNoCallerHeadersAreSentAndConflictIsRelayed()
    {
        // Given
        var heimdall = new FakeHeimdall(() => new HttpResponseMessage(HttpStatusCode.Conflict)
        {
            Content = new StringContent(
                "{\"data\":null,\"messages\":[],\"errors\":[\"A conflicting account exists.\"],\"success\":false}",
                Encoding.UTF8,
                "application/json")
        });
        await using var factory = CreateFactory(heimdall, callerKey: null);
        using var client = factory.CreateClient();

        // When
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/google")
        {
            Content = JsonContent.Create(new { idToken = "id-token" })
        };
        request.Headers.Add("X-Forwarded-For", EndUser);
        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        // Then
        Assert.Equal(1, heimdall.Calls);
        Assert.Empty(heimdall.Values(HeimdallCallerHeadersHandler.CallerKeyHeader));
        Assert.Empty(heimdall.Values(HeimdallCallerHeadersHandler.ClientAddressHeader));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.False(response.Headers.Contains("Retry-After"));
        Assert.Contains("A conflicting account exists.", body, StringComparison.Ordinal);
    }

    [FunctionalFact]
    public async Task GivenPlainHttpHeimdall_WhenItRedirects_ThenTheRedirectIsNotFollowed()
    {
        // Given — Heimdall on plain HTTP redirects to a second server, which would sign the user in.
        const string signedIn =
            "{\"data\":{\"token\":\"issued\",\"expiresAt\":\"2026-09-09T13:00:00Z\",\"emailVerified\":true,\"requiresTwoFactor\":false}}";
        using var redirected = new LoopbackHttpServer(_ =>
            "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\n" +
            $"Content-Length: {Encoding.UTF8.GetByteCount(signedIn)}\r\nConnection: close\r\n\r\n{signedIn}");
        using var heimdall = new LoopbackHttpServer(_ =>
            "HTTP/1.1 307 Temporary Redirect\r\n" +
            $"Location: http://127.0.0.1:{redirected.Port}/api/auth/login\r\n" +
            "Content-Length: 0\r\nConnection: close\r\n\r\n");
        await using var factory = CreateFactory(
            heimdall: null,
            CallerKey,
            heimdallBaseUrl: $"http://127.0.0.1:{heimdall.Port}/");
        using var client = factory.CreateClient();

        // When
        using var response = await client.PostAsJsonAsync(
            "/api/auth/login",
            new { email = "user@example.test", password = "secret-in-transit" });

        // Then — Heimdall was reached over the app's own transport, and its redirect went nowhere.
        Assert.Equal(1, heimdall.Connections);
        Assert.False(response.IsSuccessStatusCode, $"Fortuna answered {(int)response.StatusCode}.");
        Assert.Equal(0, redirected.Connections);
    }

    [FunctionalFact]
    public async Task GivenTlsHeimdall_WhenItRedirectsToAnotherHost_ThenNeitherTheRequestNorTheCallerKeyFollows()
    {
        // Given — Heimdall over TLS redirects a sign-in to a second TLS server. A followed redirect drops
        // Authorization but keeps every other header, so the caller key would reach that server.
        using var certificate = LoopbackCertificate();
        using var elsewhere = new LoopbackHttpServer(
            _ => "HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n",
            certificate: certificate);
        using var heimdall = new LoopbackHttpServer(
            _ => "HTTP/1.1 302 Found\r\n" +
                 $"Location: https://127.0.0.1:{elsewhere.Port}/api/auth/login\r\n" +
                 "Content-Length: 0\r\nConnection: close\r\n\r\n",
            certificate: certificate);
        await using var factory = CreateFactory(
            heimdall: null,
            CallerKey,
            heimdallBaseUrl: $"https://127.0.0.1:{heimdall.Port}/",
            trustedCertificate: certificate);
        using var client = factory.CreateClient();

        // When
        using var response = await client.PostAsJsonAsync(
            "/api/auth/login",
            new { email = "user@example.test", password = "secret-in-transit" });

        // Then — Heimdall had the caller key over TLS; its redirect was a failed exchange and went nowhere.
        Assert.Equal(1, heimdall.Connections);
        Assert.Contains(heimdall.Heads, head => head.Contains(CallerKey, StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.DoesNotContain(elsewhere.Heads, head => head.Contains(CallerKey, StringComparison.Ordinal));
        Assert.Equal(0, elsewhere.Connections);
    }

    [FunctionalTheory]
    [InlineData("https://heimdall.example.test/")]
    [InlineData("http://heimdall-api.production:8080/")]
    public async Task GivenEitherTransport_WhenTheHeimdallClientIsBuilt_ThenItsHandlerFollowsNoRedirect(string url)
    {
        // Given
        await using var factory = CreateFactory(heimdall: null, CallerKey, heimdallBaseUrl: url);

        // When — the chain the typed client the app registered sends through, down to its primary handler.
        var handler = factory.Services.GetRequiredService<IHttpMessageHandlerFactory>()
            .CreateHandler(nameof(IHeimdallAuthGateway));
        while (handler is DelegatingHandler delegating)
        {
            handler = delegating.InnerHandler!;
        }

        // Then
        Assert.False(Assert.IsType<SocketsHttpHandler>(handler).AllowAutoRedirect);
    }

    [FunctionalFact]
    public async Task GivenClientForwardedFor_WhenRelayedToHeimdall_ThenNoForwardingHeaderReachesHeimdall()
    {
        // Given
        var heimdall = new FakeHeimdall(() => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent(
                "{\"data\":null,\"messages\":[],\"errors\":[\"Invalid credentials.\"],\"success\":false}",
                Encoding.UTF8,
                "application/json")
        });
        await using var factory = CreateFactory(heimdall, CallerKey);
        using var client = factory.CreateClient();

        // When — the client names an address of its own choosing, in both forwarding headers.
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
        {
            Content = JsonContent.Create(new { email = "user@example.test", password = "secret-in-transit" })
        };
        request.Headers.Add("X-Forwarded-For", "198.51.100.7");
        request.Headers.Add("Forwarded", "for=198.51.100.7");
        using var response = await client.SendAsync(request);

        // Then — Heimdall hears of the user only through the caller headers, never a forwarding header.
        Assert.Equal(1, heimdall.Calls);
        Assert.Empty(heimdall.Values("X-Forwarded-For"));
        Assert.Empty(heimdall.Values("Forwarded"));
        Assert.Empty(heimdall.Values("X-Real-IP"));
    }

    [FunctionalFact]
    public async Task GivenACodeThatCreatesTheAccount_WhenRegistering_ThenCreatedIsAnsweredWithoutThePerson()
    {
        // Given — Heimdall creates the account at once and names the person, as it answers a code.
        const string personId = "0c7f3a52-5d3e-4a54-9a0e-6f1c2b3d4e5f";
        var heimdall = new FakeHeimdall(() => new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = new StringContent(
                $"{{\"data\":{{\"personId\":\"{personId}\"}}," +
                "\"messages\":[\"Your account is ready. You can sign in now.\"],\"errors\":[],\"success\":true}",
                Encoding.UTF8,
                "application/json")
        });
        await using var factory = CreateFactory(heimdall, CallerKey);
        using var client = factory.CreateClient();

        // When
        using var response = await client.PostAsJsonAsync("/api/auth/register", new
        {
            name = "New Person",
            email = "new@example.test",
            password = "a-long-secret",
            invitationCode = " ABCD-EFGH-JKMN "
        });
        var body = await response.Content.ReadAsStringAsync();

        // Then — Heimdall had the trimmed code; the client hears "sign in now", and of no person.
        Assert.Contains("\"invitationCode\":\"ABCD-EFGH-JKMN\"", Assert.Single(heimdall.Bodies),
            StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Contains("Your account is ready. You can sign in now.", body, StringComparison.Ordinal);
        Assert.DoesNotContain(personId, body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("personId", body, StringComparison.OrdinalIgnoreCase);
    }

    [FunctionalFact]
    public async Task GivenCodesHeimdallRefuses_WhenSigningUp_ThenItsAnswerIsRelayedAndNoLogLineCarriesACode()
    {
        // Given — Heimdall's one answer to a code it will not take: not valid, for whatever cause, a scope
        // that takes no invitations included.
        var heimdall = new FakeHeimdall(() => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(
                "{\"data\":null,\"messages\":[],\"errors\":[\"This invitation code is not valid.\"],\"success\":false}",
                Encoding.UTF8,
                "application/json")
        });
        var log = new CollectingSink();
        await using var factory = CreateFactory(heimdall, CallerKey, log: log.Logger);
        using var client = factory.CreateClient();

        // When
        using var register = await client.PostAsJsonAsync("/api/auth/register", new
        {
            name = "New Person",
            email = "new@example.test",
            password = "a-long-secret",
            invitationCode = " NEVER-LOGGED-CODE-1 "
        });
        using var google = await client.PostAsJsonAsync("/api/auth/google", new
        {
            idToken = "id-token",
            invitationCode = "NEVER-LOGGED-CODE-2"
        });

        // Then — both answered with Heimdall's message…
        Assert.Equal(HttpStatusCode.BadRequest, register.StatusCode);
        Assert.Contains("This invitation code is not valid.", await register.Content.ReadAsStringAsync(),
            StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest, google.StatusCode);
        Assert.Contains("This invitation code is not valid.", await google.Content.ReadAsStringAsync(),
            StringComparison.Ordinal);
        Assert.Contains("\"invitationCode\":\"NEVER-LOGGED-CODE-1\"", heimdall.Bodies[0], StringComparison.Ordinal);
        // …the requests and the refusals were logged, and no line, property or exception holds a code.
        Assert.Contains(log.Lines, line =>
            line.Contains("SourceContext=\"Serilog.AspNetCore.RequestLoggingMiddleware\"", StringComparison.Ordinal) &&
            line.Contains("RequestPath=\"/api/auth/register\"", StringComparison.Ordinal) &&
            line.Contains("StatusCode=400", StringComparison.Ordinal));
        Assert.Contains(log.Lines, line => line.Contains("api/auth/google", StringComparison.Ordinal) &&
                                           line.Contains("failed with status 400", StringComparison.Ordinal));
        Assert.DoesNotContain(log.Lines, line => line.Contains("NEVER-LOGGED-CODE", StringComparison.Ordinal));
    }

    [FunctionalFact]
    public async Task GivenHeimdallIsUnreachable_WhenSigningUpWithACode_ThenUnavailableAndNoLogLineCarriesTheCode()
    {
        // Given — the transport fails. The framework's HttpClient logging writes the exception in full (at
        // Information, which Fortuna's configuration holds back by default); the code is only ever in the body.
        var heimdall = new FakeHeimdall(() => throw new HttpRequestException(
            "Connection refused (heimdall.example.test:443)",
            new SocketException((int)SocketError.ConnectionRefused)));
        var log = new CollectingSink();
        await using var factory = CreateFactory(heimdall, CallerKey, log: log.Logger);
        using var client = factory.CreateClient();

        // When
        using var register = await client.PostAsJsonAsync("/api/auth/register", new
        {
            name = "New Person",
            email = "new@example.test",
            password = "a-long-secret",
            invitationCode = "NEVER-LOGGED-CODE-3"
        });
        using var google = await client.PostAsJsonAsync("/api/auth/google", new
        {
            idToken = "id-token",
            invitationCode = "NEVER-LOGGED-CODE-3"
        });

        // Then
        Assert.Equal(HttpStatusCode.ServiceUnavailable, register.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, google.StatusCode);
        Assert.All(heimdall.Bodies, body => Assert.Contains("\"invitationCode\":\"NEVER-LOGGED-CODE-3\"", body,
            StringComparison.Ordinal));
        Assert.Contains(log.Lines, line => line.Contains("could not be completed", StringComparison.Ordinal));
        Assert.Contains(log.Lines, line => line.Contains("Connection refused", StringComparison.Ordinal));
        Assert.DoesNotContain(log.Lines, line => line.Contains("NEVER-LOGGED-CODE", StringComparison.Ordinal));
        Assert.DoesNotContain("NEVER-LOGGED-CODE", await register.Content.ReadAsStringAsync(),
            StringComparison.Ordinal);
    }

    [FunctionalFact]
    public async Task GivenACallerSuppliedScope_WhenCheckingACode_ThenHeimdallGetsFortunasScopeAndNoLineTheCode()
    {
        // Given — Heimdall's answer to a code it would accept.
        var heimdall = new FakeHeimdall(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"data\":{\"valid\":true,\"expiresAt\":\"2026-12-09T10:30:00Z\"}," +
                "\"messages\":[],\"errors\":[],\"success\":true}",
                Encoding.UTF8,
                "application/json")
        });
        var log = new CollectingSink();
        await using var factory = CreateFactory(heimdall, CallerKey, log: log.Logger);
        using var client = factory.CreateClient();

        // When — the caller names another scope, in the body and in the query.
        using var response = await client.PostAsJsonAsync($"/api/auth/invitations/check?scopeId={OtherScope}", new
        {
            code = " NEVER-LOGGED-CODE-5 ",
            scopeId = OtherScope
        });
        var body = await response.Content.ReadAsStringAsync();

        // Then — Heimdall was asked about Fortuna's scope only, by a trusted caller, with the trimmed code…
        Assert.Equal($"{{\"code\":\"NEVER-LOGGED-CODE-5\",\"scopeId\":\"{ConfiguredScope}\"}}",
            Assert.Single(heimdall.Bodies));
        Assert.Equal(["/api/auth/invitations/check"], heimdall.Targets);
        Assert.Equal([CallerKey], heimdall.Values(HeimdallCallerHeadersHandler.CallerKeyHeader));
        // …the client got its answer and never the code, and no line holds the code.
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"valid\":true", body, StringComparison.Ordinal);
        Assert.Contains("\"expiresAt\":\"2026-12-09T10:30:00Z\"", body, StringComparison.Ordinal);
        Assert.DoesNotContain("NEVER-LOGGED-CODE", body, StringComparison.Ordinal);
        Assert.DoesNotContain(OtherScope.ToString(), heimdall.Bodies[0], StringComparison.OrdinalIgnoreCase);
        Assert.Contains(log.Lines, line =>
            line.Contains("RequestPath=\"/api/auth/invitations/check\"", StringComparison.Ordinal));
        Assert.DoesNotContain(log.Lines, line => line.Contains("NEVER-LOGGED-CODE", StringComparison.Ordinal));
    }

    [FunctionalFact]
    public async Task GivenACallerSuppliedScope_WhenLookingUpTheMode_ThenHeimdallIsAskedForFortunasScope()
    {
        // Given
        var heimdall = new FakeHeimdall(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"data\":{\"mode\":\"InviteOnly\"},\"messages\":[],\"errors\":[],\"success\":true}",
                Encoding.UTF8,
                "application/json")
        });
        await using var factory = CreateFactory(heimdall, CallerKey);
        using var client = factory.CreateClient();

        // When
        using var response = await client.GetAsync($"/api/auth/registration-mode?scopeId={OtherScope}");
        var body = await response.Content.ReadAsStringAsync();

        // Then
        Assert.Equal([$"/api/auth/registration-mode?scopeId={ConfiguredScope}"], heimdall.Targets);
        Assert.Equal([CallerKey], heimdall.Values(HeimdallCallerHeadersHandler.CallerKeyHeader));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"mode\":\"InviteOnly\"", body, StringComparison.Ordinal);
    }

    [FunctionalFact]
    public async Task GivenHeimdallIsUnreachable_WhenCheckingACode_ThenUnavailableAndNoLogLineCarriesTheCode()
    {
        // Given
        var heimdall = new FakeHeimdall(() => throw new HttpRequestException(
            "Connection refused (heimdall.example.test:443)",
            new SocketException((int)SocketError.ConnectionRefused)));
        var log = new CollectingSink();
        await using var factory = CreateFactory(heimdall, CallerKey, log: log.Logger);
        using var client = factory.CreateClient();

        // When
        using var check = await client.PostAsJsonAsync("/api/auth/invitations/check", new
        {
            code = "NEVER-LOGGED-CODE-6"
        });
        using var mode = await client.GetAsync("/api/auth/registration-mode");

        // Then
        Assert.Equal(HttpStatusCode.ServiceUnavailable, check.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, mode.StatusCode);
        Assert.Contains("NEVER-LOGGED-CODE-6", heimdall.Bodies[0], StringComparison.Ordinal);
        Assert.Contains(log.Lines, line => line.Contains("Connection refused", StringComparison.Ordinal));
        Assert.DoesNotContain(log.Lines, line => line.Contains("NEVER-LOGGED-CODE", StringComparison.Ordinal));
        Assert.DoesNotContain("NEVER-LOGGED-CODE", await check.Content.ReadAsStringAsync(),
            StringComparison.Ordinal);
    }

    [FunctionalTheory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Conflict)]
    public async Task GivenHeimdallRefusesACheck_WhenCheckingACode_ThenUnavailableWithoutItsTextOrTheCode(
        HttpStatusCode status)
    {
        // Given — Heimdall answers any code valid: false, so a refusal means Fortuna, or a proxy in front
        // of Heimdall, is misconfigured.
        var heimdall = new FakeHeimdall(() => HeimdallError(status, "Upstream refusal text."));
        await using var factory = CreateFactory(heimdall, CallerKey);
        using var client = factory.CreateClient();

        // When
        using var response = await client.PostAsJsonAsync("/api/auth/invitations/check", new
        {
            code = "NEVER-ECHOED-CODE-7"
        });
        var body = await response.Content.ReadAsStringAsync();

        // Then
        Assert.Equal(1, heimdall.Calls);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains(HeimdallAuthMessages.ServiceUnavailable, body, StringComparison.Ordinal);
        Assert.DoesNotContain("Upstream refusal text.", body, StringComparison.Ordinal);
        Assert.DoesNotContain("NEVER-ECHOED-CODE", body, StringComparison.Ordinal);
    }

    [FunctionalTheory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Conflict)]
    public async Task GivenHeimdallRefusesAModeLookup_WhenLookingUpTheMode_ThenUnavailableWithoutItsText(
        HttpStatusCode status)
    {
        // Given
        var heimdall = new FakeHeimdall(() => HeimdallError(status, "Upstream refusal text."));
        await using var factory = CreateFactory(heimdall, CallerKey);
        using var client = factory.CreateClient();

        // When
        using var response = await client.GetAsync("/api/auth/registration-mode");
        var body = await response.Content.ReadAsStringAsync();

        // Then
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains(HeimdallAuthMessages.ServiceUnavailable, body, StringComparison.Ordinal);
        Assert.DoesNotContain("Upstream refusal text.", body, StringComparison.Ordinal);
    }

    [FunctionalTheory]
    [InlineData(HttpStatusCode.Conflict, "A person with this email already exists.", HttpStatusCode.Conflict,
        "A person with this email already exists.")]
    [InlineData(HttpStatusCode.Forbidden, "Google sign-in is not available for this scope.",
        HttpStatusCode.Unauthorized, HeimdallAuthMessages.AuthenticationRejected)]
    public async Task GivenHeimdallRefusesAGoogleSignUpWithACode_WhenSigningUp_ThenItIsAnsweredAsUc82States(
        HttpStatusCode heimdallStatus, string heimdallMessage, HttpStatusCode expectedStatus, string expectedMessage)
    {
        // Given — Heimdall's answers to a Google sign-up with a code for an address the scope already holds
        // (AuthMessages.EmailAlreadyExists, 409), and to Google in a Closed scope, where Google sign-in can't be
        // on (AuthMessages.GoogleSignInUnavailable, 403). Neither is the password registration's answer.
        var heimdall = new FakeHeimdall(() => HeimdallError(heimdallStatus, heimdallMessage));
        await using var factory = CreateFactory(heimdall, CallerKey);
        using var client = factory.CreateClient();

        // When
        using var response = await client.PostAsJsonAsync("/api/auth/google", new
        {
            idToken = "id-token",
            invitationCode = "NEVER-ECHOED-CODE-8"
        });
        var body = await response.Content.ReadAsStringAsync();

        // Then
        Assert.Equal(expectedStatus, response.StatusCode);
        Assert.Contains(expectedMessage, body, StringComparison.Ordinal);
        Assert.DoesNotContain("NEVER-ECHOED-CODE", body, StringComparison.Ordinal);
    }

    private static HttpResponseMessage HeimdallError(HttpStatusCode status, string message) =>
        new(status)
        {
            Content = new StringContent(
                $"{{\"data\":null,\"messages\":[],\"errors\":[\"{message}\"],\"success\":false}}",
                Encoding.UTF8,
                "application/json")
        };

    [Ipv6LoopbackFact]
    public async Task GivenPlainHttpHeimdallOnIpv6Loopback_WhenTheAppsClientSends_ThenTheServerAnswers()
    {
        // Given — Heimdall on [::1]: the app's handler hands the connector the bracketed literal.
        using var heimdall = new LoopbackHttpServer(
            _ => "HTTP/1.1 204 No Content\r\nContent-Length: 0\r\nConnection: close\r\n\r\n",
            IPAddress.IPv6Loopback);
        await using var factory = CreateFactory(
            heimdall: null,
            CallerKey,
            heimdallBaseUrl: $"http://[::1]:{heimdall.Port}/");
        var client = factory.Services.GetRequiredService<IHttpClientFactory>()
            .CreateClient(nameof(IHeimdallAuthGateway));

        // When — the typed client the app registered, with its own primary handler and connector.
        using var response = await client.GetAsync(client.BaseAddress);

        // Then
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(1, heimdall.Connections);
    }

    private static WebApplicationFactory<Program> CreateFactory(
        FakeHeimdall? heimdall,
        string? callerKey,
        string heimdallBaseUrl = DefaultHeimdallBaseUrl,
        X509Certificate2? trustedCertificate = null,
        Serilog.ILogger? log = null)
    {
        foreach (var setting in ValidSettings(callerKey, heimdallBaseUrl))
        {
            Environment.SetEnvironmentVariable(setting.Key, setting.Value);
        }

        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(Environments.Development);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.AddSingleton<IStartupFilter>(new ConnectionStartupFilter(IPAddress.Parse(Proxy)));
                if (heimdall is not null)
                {
                    // Replaces only the network under the typed client the app registered.
                    services.AddHttpClient<IHeimdallAuthGateway, HeimdallAuthGateway>()
                        .ConfigurePrimaryHttpMessageHandler(() => heimdall);
                }
                if (log is not null)
                {
                    // Every line the app writes during a request: whatever logs through the framework's
                    // loggers (the gateway, the middleware, ASP.NET Core itself) and Serilog's request log.
                    services.AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(
                        new SerilogLoggerFactory(log));
                    services.Configure<RequestLoggingOptions>(options => options.Logger = log);
                }
                if (trustedCertificate is not null)
                {
                    // Trusts the test's certificate in whichever handler the app built, changing nothing else.
                    services.Configure<HttpClientFactoryOptions>(nameof(IHeimdallAuthGateway), options =>
                        options.HttpMessageHandlerBuilderActions.Add(builder =>
                            Trust(builder.PrimaryHandler, trustedCertificate)));
                }
            });
        });
    }

    private static void Trust(HttpMessageHandler handler, X509Certificate2 trusted)
    {
        var sockets = handler as SocketsHttpHandler ?? throw new InvalidOperationException(
            $"No way to trust a certificate in {handler.GetType()}.");
        sockets.SslOptions.RemoteCertificateValidationCallback = (_, presented, _, _) =>
            presented is not null && presented.GetRawCertData().AsSpan().SequenceEqual(trusted.RawData);
    }

    /// <summary>A self-signed certificate for 127.0.0.1, valid for the next hour.</summary>
    private static X509Certificate2 LoopbackCertificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5),
            DateTimeOffset.UtcNow.AddHours(1));

        // A PKCS#12 round trip leaves the private key in a form SslStream can use on every platform.
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pkcs12), null);
    }

    private static Dictionary<string, string?> ValidSettings(string? callerKey, string heimdallBaseUrl) => new()
    {
        ["FORTUNA_DATA_CONNECTIONSTRING"] = TestDatabase.Unreachable,
        ["FORTUNA_DATA_DATABASETYPE"] = "PostgreSql",
        ["FORTUNA_STORAGE_PROVIDER"] = "Filesystem",
        ["FORTUNA_STORAGE_PATH"] = Path.Combine(Path.GetTempPath(), "fortuna-api-tests"),
        ["FORTUNA_LOG_DIRECTORY"] = Path.Combine(Path.GetTempPath(), "fortuna-api-test-logs"),
        ["FORTUNA_AUTH_TOKEN_ISSUER"] = "heimdall-tests",
        ["FORTUNA_AUTH_TOKEN_AUDIENCE"] = "fortuna-tests",
        ["FORTUNA_AUTH_TOKEN_EXPIRATION_IN_SECONDS"] = "3600",
        ["FORTUNA_DEFAULT_DISPLAY_CURRENCY"] = "BRL",
        ["FORTUNA_LOCALE"] = "pt-BR",
        ["FORTUNA_LOCAL_AUTH_ENABLED"] = "false",
        ["FORTUNA_HEIMDALL_BASE_URL"] = heimdallBaseUrl,
        ["FORTUNA_HEIMDALL_JWKS_URL"] = TestHeimdallKeySet.Url,
        ["FORTUNA_LOCAL_TOKEN_SECRET"] = "fortuna-tests-local-token-secret-with-enough-entropy",
        ["FORTUNA_HEIMDALL_SCOPE_ID"] = "00000000-0000-0000-0000-000000000076",
        ["FORTUNA_HEIMDALL_CALLER_KEY"] = callerKey,
        ["FORTUNA_FORWARDED_KNOWN_NETWORKS"] = "10.0.0.0/8",
        ["FORTUNA_FORWARDED_KNOWN_PROXIES"] = null
    };

    /// <summary>Stands in for Heimdall's network: records what arrived and answers as configured.</summary>
    private sealed class FakeHeimdall(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        // Copied on arrival: the gateway disposes each request once it has its answer.
        private readonly List<(string Name, string Value)> _headers = [];
        private readonly List<string> _bodies = [];
        private readonly List<string> _targets = [];

        public int Calls { get; private set; }

        /// <summary>Each request's body, in the order they arrived.</summary>
        public IReadOnlyList<string> Bodies => _bodies;

        /// <summary>Each request's path and query, in the order they arrived.</summary>
        public IReadOnlyList<string> Targets => _targets;

        public IReadOnlyList<string> Values(string header) =>
            _headers.Where(entry => entry.Name == header).Select(entry => entry.Value).ToList();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Calls++;
            _targets.Add(request.RequestUri?.PathAndQuery ?? string.Empty);
            _headers.AddRange(request.Headers.SelectMany(
                header => header.Value.Select(value => (header.Key, value))));
            _bodies.Add(request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken));

            return answer();
        }
    }

    /// <summary>
    ///     Keeps every event the app logs, at every level, as the text a sink could write of it: the rendered
    ///     message, each property and the exception in full.
    /// </summary>
    private sealed class CollectingSink : ILogEventSink
    {
        private readonly ConcurrentQueue<LogEvent> _events = new();

        public CollectingSink() =>
            Logger = new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(this).CreateLogger();

        public Serilog.ILogger Logger { get; }

        public IReadOnlyList<string> Lines => _events.Select(logEvent =>
            string.Join(' ', new[] { logEvent.RenderMessage() }
                .Concat(logEvent.Properties.Select(property => $"{property.Key}={property.Value}"))
                .Append(logEvent.Exception?.ToString() ?? string.Empty))).ToList();

        public void Emit(LogEvent logEvent) => _events.Enqueue(logEvent);
    }

    /// <summary>
    ///     A server on a loopback port that reads each request's head, answers it with a fixed raw
    ///     response and closes the connection, counting the connections it accepted. Given a
    ///     certificate, it speaks TLS.
    /// </summary>
    private sealed class LoopbackHttpServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly X509Certificate2? _certificate;
        private readonly CancellationTokenSource _stopping = new();
        private readonly ConcurrentQueue<string> _heads = new();
        private int _connections;

        public LoopbackHttpServer(
            Func<string, string> answer,
            IPAddress? address = null,
            X509Certificate2? certificate = null)
        {
            _certificate = certificate;
            _listener = new TcpListener(address ?? IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = ServeAsync(answer);
        }

        public int Port { get; }

        public int Connections => Volatile.Read(ref _connections);

        /// <summary>The head of each request received, request line and headers.</summary>
        public IReadOnlyCollection<string> Heads => _heads.ToArray();

        public void Dispose()
        {
            // The source is cancelled, not disposed: the serving loop may still be reading its token.
            _stopping.Cancel();
            _listener.Stop();
        }

        private async Task ServeAsync(Func<string, string> answer)
        {
            while (!_stopping.IsCancellationRequested)
            {
                TcpClient connection;
                try
                {
                    connection = await _listener.AcceptTcpClientAsync(_stopping.Token);
                }
                catch (Exception exception) when (exception is OperationCanceledException or
                                                      ObjectDisposedException or SocketException)
                {
                    // The test is over: the listener stopped.
                    return;
                }

                Interlocked.Increment(ref _connections);
                using (connection)
                {
                    try
                    {
                        await using var stream = await OpenAsync(connection.GetStream(), _stopping.Token);
                        var head = await ReadHeadAsync(stream, _stopping.Token);
                        _heads.Enqueue(head);
                        await stream.WriteAsync(Encoding.UTF8.GetBytes(answer(head)), _stopping.Token);
                        // Ends the answer cleanly, then drains what the client still sends, so closing
                        // never resets the connection under a response the client has yet to read.
                        connection.Client.Shutdown(SocketShutdown.Send);
                        await DrainAsync(stream, _stopping.Token);
                    }
                    catch (Exception exception) when (exception is OperationCanceledException or
                                                          IOException or SocketException or
                                                          AuthenticationException)
                    {
                        // The client went away or refused the handshake, or the test is over; the next
                        // connection is served.
                    }
                }
            }
        }

        private async Task<Stream> OpenAsync(NetworkStream network, CancellationToken cancellationToken)
        {
            if (_certificate is null)
            {
                return network;
            }

            var tls = new SslStream(network, leaveInnerStreamOpen: true);
            try
            {
                await tls.AuthenticateAsServerAsync(
                    new SslServerAuthenticationOptions { ServerCertificate = _certificate },
                    cancellationToken);

                return tls;
            }
            catch
            {
                await tls.DisposeAsync();
                throw;
            }
        }

        private static async Task DrainAsync(Stream stream, CancellationToken cancellationToken)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var buffer = new byte[4096];
            while (await stream.ReadAsync(buffer, timeout.Token) > 0)
            {
            }
        }

        private static async Task<string> ReadHeadAsync(Stream stream, CancellationToken cancellationToken)
        {
            var buffer = new byte[4096];
            var received = new StringBuilder();
            while (!received.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                var read = await stream.ReadAsync(buffer, cancellationToken);
                if (read == 0)
                {
                    break;
                }

                received.Append(Encoding.ASCII.GetString(buffer, 0, read));
            }

            return received.ToString();
        }
    }

    /// <summary>A functional fact, skipped with its reason where the host has no IPv6 loopback.</summary>
    private sealed class Ipv6LoopbackFactAttribute : FunctionalFactAttribute
    {
        public Ipv6LoopbackFactAttribute(
            [CallerFilePath] string? sourceFilePath = null,
            [CallerLineNumber] int sourceLineNumber = -1)
            : base(sourceFilePath: sourceFilePath, sourceLineNumber: sourceLineNumber)
        {
            if (Skip is null && !HasIpv6Loopback())
            {
                Skip = "This host has no IPv6 loopback address (::1) to listen on.";
            }
        }

        private static bool HasIpv6Loopback()
        {
            if (!Socket.OSSupportsIPv6)
            {
                return false;
            }

            try
            {
                var probe = new TcpListener(IPAddress.IPv6Loopback, 0);
                probe.Start();
                probe.Stop();

                return true;
            }
            catch (SocketException)
            {
                return false;
            }
        }
    }

    /// <summary>Gives every request the reverse proxy's connection address.</summary>
    private sealed class ConnectionStartupFilter(IPAddress remoteAddress) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                context.Connection.RemoteIpAddress = remoteAddress;

                return nextMiddleware(context);
            });
            next(app);
        };
    }
}
