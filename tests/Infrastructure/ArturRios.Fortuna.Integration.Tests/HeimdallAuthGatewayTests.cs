using System.Net;
using System.Net.Http.Headers;
using System.Text;
using ArturRios.Fortuna.Integration.Security;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Security;
using ArturRios.Util.Test.Attributes;
using Microsoft.Extensions.Logging;

namespace ArturRios.Fortuna.Integration.Tests;

public sealed class HeimdallAuthGatewayTests
{
    private const string PrivateNetworkRefusedTemplate =
        "Heimdall request to {Path} was refused by the private-network guard: {Refusal}";

    private static readonly Guid ScopeId = Guid.Parse("00000000-0000-0000-0000-000000000076");

    [UnitFact]
    public async Task GivenLoginRequest_WhenForwarded_ThenScopeIsAttachedAndResponseIsMapped()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, """
            {"data":{"token":"issued","expiresAt":"2026-09-09T13:00:00Z","emailVerified":true,"requiresTwoFactor":false}}
            """));
        var gateway = Gateway(handler);

        var result = await gateway.LoginAsync(
            "user@example.test", "credential", ScopeId, CancellationToken.None);

        Assert.Equal(HeimdallAuthOutcome.Succeeded, result.Outcome);
        Assert.Equal("issued", result.Data?.Token);
        Assert.Contains($"\"scopeId\":\"{ScopeId}\"", handler.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"email\":\"user@example.test\"", handler.Body, StringComparison.Ordinal);
        Assert.Contains("\"password\":\"credential\"", handler.Body, StringComparison.Ordinal);
        Assert.Equal("/api/auth/login", handler.Path);
    }

    [UnitFact]
    public async Task GivenTwoFactorChallenge_WhenForwarded_ThenChallengeShapeIsPreserved()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, """
            {"data":{"token":null,"expiresAt":null,"emailVerified":null,"requiresTwoFactor":true,"challengeToken":"challenge","availableMethods":["App"]}}
            """));
        var gateway = Gateway(handler);

        var result = await gateway.LoginAsync(
            "user@example.test", "credential", ScopeId, CancellationToken.None);

        Assert.True(result.Data?.RequiresTwoFactor);
        Assert.Equal("challenge", result.Data?.ChallengeToken);
        Assert.Equal(["App"], result.Data?.AvailableMethods);
    }

    [UnitTheory]
    [InlineData(HttpStatusCode.BadRequest, HeimdallAuthOutcome.InvalidRequest)]
    [InlineData(HttpStatusCode.Unauthorized, HeimdallAuthOutcome.Rejected)]
    [InlineData(HttpStatusCode.Forbidden, HeimdallAuthOutcome.Rejected)]
    [InlineData(HttpStatusCode.NotFound, HeimdallAuthOutcome.NotFound)]
    [InlineData(HttpStatusCode.UnprocessableEntity, HeimdallAuthOutcome.Unavailable)]
    [InlineData(HttpStatusCode.InternalServerError, HeimdallAuthOutcome.Unavailable)]
    [InlineData(HttpStatusCode.BadGateway, HeimdallAuthOutcome.Unavailable)]
    [InlineData(HttpStatusCode.ServiceUnavailable, HeimdallAuthOutcome.Unavailable)]
    public async Task GivenUpstreamFailure_WhenForwarded_ThenOnlySafeOutcomeIsReturned(
        HttpStatusCode status,
        HeimdallAuthOutcome expected)
    {
        var handler = new RecordingHandler(_ => Json(status,
            "{\"errors\":[\"sensitive upstream detail\"]}"));

        var result = await Gateway(handler).LoginAsync(
            "user@example.test", "credential", ScopeId, CancellationToken.None);

        Assert.Equal(expected, result.Outcome);
        Assert.Null(result.Data);
        Assert.Null(result.Message);
        Assert.Null(result.RetryAfterSeconds);
    }

    /// <summary>
    /// The client never follows a redirect, so a 3xx reaches the gateway as Heimdall's answer: it is a
    /// failed exchange, and its text is kept out like any other refusal's.
    /// </summary>
    [UnitTheory]
    [InlineData(HttpStatusCode.MovedPermanently)]
    [InlineData(HttpStatusCode.Found)]
    [InlineData(HttpStatusCode.SeeOther)]
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    [InlineData(HttpStatusCode.PermanentRedirect)]
    public async Task GivenHeimdallRedirects_WhenForwarded_ThenTheExchangeIsUnavailable(HttpStatusCode status)
    {
        var handler = new RecordingHandler(_ =>
        {
            var response = Json(status, "{\"errors\":[\"sensitive upstream detail\"]}");
            response.Headers.Location = new Uri("https://elsewhere.example.test/api/auth/login");

            return response;
        });

        var result = await Gateway(handler).LoginAsync(
            "user@example.test", "credential", ScopeId, CancellationToken.None);

        Assert.Equal(HeimdallAuthOutcome.Unavailable, result.Outcome);
        Assert.Null(result.Data);
        Assert.Null(result.Message);
    }

    [UnitFact]
    public async Task GivenHeimdallRateLimitsWithRetryAfter_WhenForwarded_ThenItsMessageAndWaitAreCarried()
    {
        var handler = new RecordingHandler(_ => WithRetryAfter(
            Json(HttpStatusCode.TooManyRequests, "{\"errors\":[\"Too many requests.\"]}"), "37"));

        var result = await Gateway(handler).LoginAsync(
            "user@example.test", "credential", ScopeId, CancellationToken.None);

        Assert.Equal(HeimdallAuthOutcome.RateLimited, result.Outcome);
        Assert.Equal("Too many requests.", result.Message);
        Assert.Equal(37, result.RetryAfterSeconds);
        Assert.Null(result.Data);
    }

    [UnitFact]
    public async Task GivenHeimdallRateLimitsWithoutRetryAfter_WhenForwarded_ThenOnlyItsMessageIsCarried()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.TooManyRequests,
            "{\"errors\":[\"An email of this kind was sent to you recently. Try again in a few minutes.\"]}"));

        var result = await Gateway(handler).ResendVerificationAsync("bearer-token", CancellationToken.None);

        Assert.Equal(HeimdallAuthOutcome.RateLimited, result.Outcome);
        Assert.Equal(
            "An email of this kind was sent to you recently. Try again in a few minutes.",
            result.Message);
        Assert.Null(result.RetryAfterSeconds);
    }

    [UnitTheory]
    [InlineData("0", 0)]
    [InlineData("86400", 86400)]
    [InlineData("soon", null)]
    [InlineData("-5", null)]
    [InlineData("1.5", null)]
    [InlineData("Wed, 21 Oct 2026 07:28:00 GMT", null)]
    [InlineData("99999999999", null)]
    public async Task GivenARetryAfterValue_WhenHeimdallRateLimits_ThenOnlyValidDeltaSecondsAreCarried(
        string value, int? expected)
    {
        var handler = new RecordingHandler(_ => WithRetryAfter(
            Json(HttpStatusCode.TooManyRequests, "{\"errors\":[\"Too many requests.\"]}"), value));

        var result = await Gateway(handler).RegisterAsync(
            "New Person", "new@example.test", "a-long-secret", ScopeId, null, CancellationToken.None);

        Assert.Equal(HeimdallAuthOutcome.RateLimited, result.Outcome);
        Assert.Equal(expected, result.RetryAfterSeconds);
    }

    [UnitTheory]
    [InlineData("Too Many Requests", "text/plain")]
    [InlineData("{}", "application/json")]
    [InlineData("{\"errors\":[]}", "application/json")]
    [InlineData("{\"errors\":[\"  \"]}", "application/json")]
    [InlineData("{\"errors\":", "application/json")]
    public async Task GivenARateLimitWithoutHeimdallsMessage_WhenForwarded_ThenItIsStillRateLimitedWithNoMessage(
        string body, string mediaType)
    {
        var handler = new RecordingHandler(_ => WithRetryAfter(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent(body, Encoding.UTF8, mediaType)
        }, "12"));

        var result = await Gateway(handler).LoginAsync(
            "user@example.test", "credential", ScopeId, CancellationToken.None);

        Assert.Equal(HeimdallAuthOutcome.RateLimited, result.Outcome);
        Assert.Null(result.Message);
        Assert.Equal(12, result.RetryAfterSeconds);
    }

    [UnitTheory]
    [InlineData(HttpStatusCode.TooManyRequests, HeimdallAuthOutcome.RateLimited, 12)]
    [InlineData(HttpStatusCode.Conflict, HeimdallAuthOutcome.Conflict, null)]
    public async Task GivenARefusalWithAnUnknownCharset_WhenForwarded_ThenItIsRelayedWithNoMessage(
        HttpStatusCode status, HeimdallAuthOutcome expected, int? retryAfterSeconds)
    {
        // A proxy in front of Heimdall can name a charset .NET does not know; reading the body then
        // throws, and the refusal must still reach the caller as if it had no body.
        var content = new ByteArrayContent("<p>Slow down</p>"u8.ToArray());
        content.Headers.TryAddWithoutValidation("Content-Type", "text/html; charset=x-bogus");
        var handler = new RecordingHandler(_ => WithRetryAfter(new HttpResponseMessage(status)
        {
            Content = content
        }, "12"));

        var result = await Gateway(handler).LoginAsync(
            "user@example.test", "credential", ScopeId, CancellationToken.None);

        Assert.Equal(expected, result.Outcome);
        Assert.Null(result.Message);
        Assert.Equal(retryAfterSeconds, result.RetryAfterSeconds);
    }

    [UnitFact]
    public async Task GivenHeimdallAnswersConflict_WhenForwarded_ThenConflictWithItsMessageIsReturned()
    {
        var handler = new RecordingHandler(_ => WithRetryAfter(Json(HttpStatusCode.Conflict,
            "{\"data\":null,\"messages\":[],\"errors\":[\"Two-factor authentication is already active.\"]}"),
            "30"));

        var result = await Gateway(handler).EnableTwoFactorAsync(
            ["App"], "bearer-token", CancellationToken.None);

        Assert.Equal(HeimdallAuthOutcome.Conflict, result.Outcome);
        Assert.Equal("Two-factor authentication is already active.", result.Message);
        Assert.Null(result.RetryAfterSeconds);
        Assert.Null(result.Data);
    }

    [UnitFact]
    public async Task GivenHeimdallAnswersConflictWithoutAMessage_WhenForwarded_ThenConflictIsReturned()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.Conflict, "{}"));

        var result = await Gateway(handler).GoogleSignInAsync("id-token", ScopeId, null, CancellationToken.None);

        Assert.Equal(HeimdallAuthOutcome.Conflict, result.Outcome);
        Assert.Null(result.Message);
    }

    [UnitFact]
    public async Task GivenARelayedRefusal_WhenLogged_ThenHeimdallsMessageIsNotWritten()
    {
        var logger = new ListLogger();
        var gateway = new HeimdallAuthGateway(
            new HttpClient(new RecordingHandler(_ => Json(HttpStatusCode.TooManyRequests,
                "{\"errors\":[\"relayed-upstream-message\"]}")))
            {
                BaseAddress = new Uri("https://heimdall.example.test/")
            },
            logger);

        await gateway.LoginAsync("user@example.test", "credential", ScopeId, CancellationToken.None);
        var log = string.Join(' ', logger.Messages);

        Assert.DoesNotContain("relayed-upstream-message", log, StringComparison.Ordinal);
        Assert.DoesNotContain("credential", log, StringComparison.Ordinal);
        Assert.Contains("429", log, StringComparison.Ordinal);
    }

    [UnitFact]
    public async Task GivenHeimdallIsUnreachable_WhenForwarded_ThenUnavailableIsReturned()
    {
        var gateway = Gateway(new ThrowingHandler());

        var result = await gateway.GoogleSignInAsync(
            "id-token", ScopeId, null, CancellationToken.None);

        Assert.Equal(HeimdallAuthOutcome.Unavailable, result.Outcome);
    }

    [UnitFact]
    public async Task GivenAuthenticatedSignOut_WhenForwarded_ThenBearerTokenIsCarriedOnlyInHeader()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, "{\"data\":{}}"));

        var result = await Gateway(handler).GoogleSignOutAsync(
            "sensitive-token", CancellationToken.None);

        Assert.Equal(HeimdallAuthOutcome.Succeeded, result.Outcome);
        Assert.Equal(new AuthenticationHeaderValue("Bearer", "sensitive-token"), handler.Authorization);
        Assert.DoesNotContain("sensitive-token", handler.Body, StringComparison.Ordinal);
    }

    [UnitFact]
    public async Task GivenPasswordRecovery_WhenForwarded_ThenConfiguredScopeIsAttached()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, "{\"data\":{}}"));

        var result = await Gateway(handler).RequestPasswordRecoveryAsync(
            "user@example.test", ScopeId, CancellationToken.None);

        Assert.Equal(HeimdallAuthOutcome.Succeeded, result.Outcome);
        Assert.Equal("/api/auth/password-recovery", handler.Path);
        Assert.Contains($"\"scopeId\":\"{ScopeId}\"", handler.Body,
            StringComparison.OrdinalIgnoreCase);
    }

    [UnitFact]
    public async Task GivenRegistration_WhenForwarded_ThenExactShapeAndConfiguredScopeAreUsed()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.Accepted, "{\"data\":{}}"));

        var result = await Gateway(handler).RegisterAsync(
            "New Person", "new@example.test", "a-long-secret", ScopeId, null, CancellationToken.None);

        Assert.Equal(HeimdallAuthOutcome.Succeeded, result.Outcome);
        Assert.Equal("/api/auth/register", handler.Path);
        Assert.Equal(HttpMethod.Post, handler.Method);
        Assert.Contains("\"name\":\"New Person\"", handler.Body, StringComparison.Ordinal);
        Assert.Contains("\"email\":\"new@example.test\"", handler.Body, StringComparison.Ordinal);
        Assert.Contains("\"password\":\"a-long-secret\"", handler.Body, StringComparison.Ordinal);
        Assert.Contains($"\"scopeId\":\"{ScopeId}\"", handler.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Null(handler.Authorization);
    }

    [UnitTheory]
    [InlineData(HttpStatusCode.Forbidden, HeimdallAuthOutcome.Closed)]
    [InlineData(HttpStatusCode.BadRequest, HeimdallAuthOutcome.InvalidRequest)]
    [InlineData(HttpStatusCode.TooManyRequests, HeimdallAuthOutcome.RateLimited)]
    [InlineData(HttpStatusCode.InternalServerError, HeimdallAuthOutcome.Unavailable)]
    public async Task GivenHeimdallRefusesARegistration_WhenForwarded_ThenTheOutcomeIsMapped(
        HttpStatusCode status, HeimdallAuthOutcome expected)
    {
        var handler = new RecordingHandler(_ => Json(status, "{\"errors\":[\"upstream\"]}"));

        var result = await Gateway(handler).RegisterAsync(
            "New Person", "new@example.test", "a-long-secret", ScopeId, null, CancellationToken.None);

        Assert.Equal(expected, result.Outcome);
    }

    [UnitFact]
    public async Task GivenRegistrationWithoutACode_WhenForwarded_ThenTheBodyNamesNoInvitationCode()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.Accepted, "{\"data\":{}}"));

        await Gateway(handler).RegisterAsync(
            "New Person", "new@example.test", "a-long-secret", ScopeId, null, CancellationToken.None);

        Assert.Equal(
            $"{{\"name\":\"New Person\",\"email\":\"new@example.test\",\"password\":\"a-long-secret\"," +
            $"\"scopeId\":\"{ScopeId}\"}}",
            handler.Body);
    }

    [UnitFact]
    public async Task GivenRegistrationWithACode_WhenForwarded_ThenTheCodeTravelsInTheBody()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.Created,
            "{\"data\":{\"personId\":\"00000000-0000-0000-0000-000000000099\"}}"));

        await Gateway(handler).RegisterAsync(
            "New Person", "new@example.test", "a-long-secret", ScopeId, "ABCD-EFGH-JKMN",
            CancellationToken.None);

        Assert.Equal("/api/auth/register", handler.Path);
        Assert.Equal(
            $"{{\"name\":\"New Person\",\"email\":\"new@example.test\",\"password\":\"a-long-secret\"," +
            $"\"scopeId\":\"{ScopeId}\",\"invitationCode\":\"ABCD-EFGH-JKMN\"}}",
            handler.Body);
    }

    [UnitTheory]
    [InlineData(HttpStatusCode.Created, "{\"data\":{\"personId\":\"00000000-0000-0000-0000-000000000099\"}}", true)]
    [InlineData(HttpStatusCode.Accepted, "{\"data\":{}}", false)]
    [InlineData(HttpStatusCode.Accepted, "{\"data\":{\"personId\":null}}", false)]
    public async Task GivenHeimdallAcceptsARegistration_WhenForwarded_ThenItSaysWhetherTheAccountWasCreated(
        HttpStatusCode status, string body, bool accountCreated)
    {
        var handler = new RecordingHandler(_ => Json(status, body));

        var result = await Gateway(handler).RegisterAsync(
            "New Person", "new@example.test", "a-long-secret", ScopeId, "ABCD-EFGH-JKMN",
            CancellationToken.None);

        Assert.Equal(HeimdallAuthOutcome.Succeeded, result.Outcome);
        Assert.Equal(new HeimdallRegistrationResult(accountCreated), result.Data);
    }

    [UnitTheory]
    [InlineData("{\"data\":null,\"errors\":[\"This scope accepts registrations by invitation only.\"]}",
        HeimdallAuthOutcome.InvitationRequired)]
    [InlineData("{\"data\":null,\"errors\":[\" This scope accepts registrations by invitation only. \"]}",
        HeimdallAuthOutcome.InvitationRequired)]
    [InlineData("{\"data\":null,\"errors\":[\"This instance is not accepting new accounts.\"]}",
        HeimdallAuthOutcome.Closed)]
    [InlineData("{\"data\":null,\"errors\":[\"this scope accepts registrations by invitation only.\"]}",
        HeimdallAuthOutcome.Closed)]
    [InlineData("{}", HeimdallAuthOutcome.Closed)]
    [InlineData("Forbidden", HeimdallAuthOutcome.Closed)]
    public async Task GivenHeimdallForbidsARegistration_WhenForwarded_ThenOnlyItsInviteOnlyAnswerAsksForACode(
        string body, HeimdallAuthOutcome expected)
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.Forbidden, body));

        var result = await Gateway(handler).RegisterAsync(
            "New Person", "new@example.test", "a-long-secret", ScopeId, null, CancellationToken.None);

        Assert.Equal(expected, result.Outcome);
        Assert.Null(result.Message);
        Assert.Null(result.Data);
    }

    [UnitFact]
    public async Task GivenHeimdallRefusesARegistrationsCode_WhenForwarded_ThenItsMessageIsKept()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.BadRequest,
            "{\"data\":null,\"messages\":[],\"errors\":[\"This invitation code is not valid.\"]}"));

        var result = await Gateway(handler).RegisterAsync(
            "New Person", "new@example.test", "a-long-secret", ScopeId, "ABCD-EFGH-JKMN",
            CancellationToken.None);

        Assert.Equal(HeimdallAuthOutcome.InvalidRequest, result.Outcome);
        Assert.Equal("This invitation code is not valid.", result.Message);
        Assert.Null(result.Data);
    }

    [UnitTheory]
    [InlineData("{}", "application/json")]
    [InlineData("Bad Request", "text/plain")]
    public async Task GivenAMalformedRegistrationWithoutHeimdallsMessage_WhenForwarded_ThenNoMessageIsCarried(
        string body, string mediaType)
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(body, Encoding.UTF8, mediaType)
        });

        var result = await Gateway(handler).RegisterAsync(
            "New Person", "new@example.test", "a-long-secret", ScopeId, null, CancellationToken.None);

        Assert.Equal(HeimdallAuthOutcome.InvalidRequest, result.Outcome);
        Assert.Null(result.Message);
    }

    [UnitFact]
    public async Task GivenGoogleSignInWithoutACode_WhenForwarded_ThenTheBodyNamesNoInvitationCode()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK,
            "{\"data\":{\"token\":\"issued\",\"expiresAt\":\"2026-09-09T13:00:00Z\",\"emailVerified\":true}}"));

        var result = await Gateway(handler).GoogleSignInAsync(
            "id-token", ScopeId, null, CancellationToken.None);

        Assert.Equal(HeimdallAuthOutcome.Succeeded, result.Outcome);
        Assert.Equal("/api/auth/google", handler.Path);
        Assert.Equal($"{{\"idToken\":\"id-token\",\"scopeId\":\"{ScopeId}\"}}", handler.Body);
    }

    [UnitFact]
    public async Task GivenGoogleSignInWithACode_WhenForwarded_ThenTheCodeTravelsInTheBody()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK,
            "{\"data\":{\"token\":\"issued\",\"expiresAt\":\"2026-09-09T13:00:00Z\",\"emailVerified\":true}}"));

        var result = await Gateway(handler).GoogleSignInAsync(
            "id-token", ScopeId, "ABCD-EFGH-JKMN", CancellationToken.None);

        Assert.Equal(HeimdallAuthOutcome.Succeeded, result.Outcome);
        Assert.Equal("issued", result.Data?.Token);
        Assert.Equal(
            $"{{\"idToken\":\"id-token\",\"scopeId\":\"{ScopeId}\",\"invitationCode\":\"ABCD-EFGH-JKMN\"}}",
            handler.Body);
    }

    [UnitFact]
    public async Task GivenHeimdallAsksAGoogleSignUpForACode_WhenForwarded_ThenInvitationRequiredIsReturned()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.Forbidden,
            "{\"data\":null,\"errors\":[\"This scope accepts registrations by invitation only.\"]}"));

        var result = await Gateway(handler).GoogleSignInAsync(
            "id-token", ScopeId, null, CancellationToken.None);

        Assert.Equal(HeimdallAuthOutcome.InvitationRequired, result.Outcome);
    }

    [UnitFact]
    public async Task GivenHeimdallRefusesAGoogleSignUpsCode_WhenForwarded_ThenItsMessageIsKept()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.BadRequest,
            "{\"data\":null,\"errors\":[\"This invitation code is not valid.\"]}"));

        var result = await Gateway(handler).GoogleSignInAsync(
            "id-token", ScopeId, "ABCD-EFGH-JKMN", CancellationToken.None);

        Assert.Equal(HeimdallAuthOutcome.InvalidRequest, result.Outcome);
        Assert.Equal("This invitation code is not valid.", result.Message);
    }

    [UnitFact]
    public async Task GivenACodeWithSurroundingSpaces_WhenRegistering_ThenItIsSentTrimmed()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.Created, "{\"data\":{}}"));

        await Gateway(handler).RegisterAsync(
            "New Person", "new@example.test", "a-long-secret", ScopeId, "  ABCD-EFGH-JKMN \t",
            CancellationToken.None);

        Assert.Equal(
            $"{{\"name\":\"New Person\",\"email\":\"new@example.test\",\"password\":\"a-long-secret\"," +
            $"\"scopeId\":\"{ScopeId}\",\"invitationCode\":\"ABCD-EFGH-JKMN\"}}",
            handler.Body);
    }

    [UnitTheory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" \t\n")]
    public async Task GivenABlankCode_WhenRegistering_ThenTheBodyNamesNoInvitationCode(string code)
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.Accepted, "{\"data\":{}}"));

        await Gateway(handler).RegisterAsync(
            "New Person", "new@example.test", "a-long-secret", ScopeId, code, CancellationToken.None);

        Assert.Equal(
            $"{{\"name\":\"New Person\",\"email\":\"new@example.test\",\"password\":\"a-long-secret\"," +
            $"\"scopeId\":\"{ScopeId}\"}}",
            handler.Body);
    }

    [UnitFact]
    public async Task GivenACodeWithSurroundingSpaces_WhenSigningInWithGoogle_ThenItIsSentTrimmed()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK,
            "{\"data\":{\"token\":\"issued\",\"expiresAt\":\"2026-09-09T13:00:00Z\",\"emailVerified\":true}}"));

        await Gateway(handler).GoogleSignInAsync("id-token", ScopeId, " ABCD-EFGH-JKMN  ", CancellationToken.None);

        Assert.Equal(
            $"{{\"idToken\":\"id-token\",\"scopeId\":\"{ScopeId}\",\"invitationCode\":\"ABCD-EFGH-JKMN\"}}",
            handler.Body);
    }

    [UnitTheory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" \t\n")]
    public async Task GivenABlankCode_WhenSigningInWithGoogle_ThenTheBodyNamesNoInvitationCode(string code)
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK,
            "{\"data\":{\"token\":\"issued\",\"expiresAt\":\"2026-09-09T13:00:00Z\",\"emailVerified\":true}}"));

        await Gateway(handler).GoogleSignInAsync("id-token", ScopeId, code, CancellationToken.None);

        Assert.Equal($"{{\"idToken\":\"id-token\",\"scopeId\":\"{ScopeId}\"}}", handler.Body);
    }

    [UnitFact]
    public async Task GivenACodeWithSurroundingSpaces_WhenChecked_ThenItIsSentTrimmed()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK,
            "{\"data\":{\"valid\":false,\"expiresAt\":null}}"));

        await Gateway(handler).CheckInvitationCodeAsync(" ABCD-EFGH-JKMN ", ScopeId, CancellationToken.None);

        Assert.Equal($"{{\"code\":\"ABCD-EFGH-JKMN\",\"scopeId\":\"{ScopeId}\"}}", handler.Body);
    }

    [UnitFact]
    public async Task GivenNoCode_WhenChecked_ThenHeimdallsAnswerIsReturnedRatherThanAnException()
    {
        // The route refuses a missing code before it gets here; the gateway still must not throw on one.
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.BadRequest,
            "{\"data\":null,\"errors\":[\"Code is required.\"]}"));

        var result = await Gateway(handler).CheckInvitationCodeAsync(null!, ScopeId, CancellationToken.None);

        Assert.Equal(HeimdallAuthOutcome.InvalidRequest, result.Outcome);
        Assert.Equal($"{{\"code\":null,\"scopeId\":\"{ScopeId}\"}}", handler.Body);
    }

    [UnitFact]
    public async Task GivenFortunasInviteOnlyMessage_WhenHeimdallForbidsWithIt_ThenInvitationRequiredIsReturned()
    {
        // The one copy of Heimdall's AuthMessages.RegistrationByInvitationOnly, as Fortuna relays it.
        Assert.Equal("This scope accepts registrations by invitation only.",
            HeimdallAuthMessages.RegistrationByInvitationOnly);
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.Forbidden,
            $"{{\"data\":null,\"errors\":[\"{HeimdallAuthMessages.RegistrationByInvitationOnly}\"]}}"));

        var result = await Gateway(handler).RegisterAsync(
            "New Person", "new@example.test", "a-long-secret", ScopeId, null, CancellationToken.None);

        Assert.Equal(HeimdallAuthOutcome.InvitationRequired, result.Outcome);
    }

    [UnitFact]
    public async Task GivenAnInvitationCodeCheck_WhenForwarded_ThenExactShapeIsUsedAndTheAnswerIsParsed()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK,
            "{\"data\":{\"valid\":true,\"expiresAt\":\"2026-12-09T10:30:00Z\"}}"));

        var result = await Gateway(handler).CheckInvitationCodeAsync(
            "ABCD-EFGH-JKMN", ScopeId, CancellationToken.None);

        Assert.Equal(HeimdallAuthOutcome.Succeeded, result.Outcome);
        Assert.Equal(
            new HeimdallInvitationCheckResult(true, new DateTime(2026, 12, 9, 10, 30, 0, DateTimeKind.Utc)),
            result.Data);
        Assert.Equal(DateTimeKind.Utc, result.Data!.ExpiresAt!.Value.Kind);
        Assert.Equal("/api/auth/invitations/check", handler.Path);
        Assert.Equal(HttpMethod.Post, handler.Method);
        Assert.Equal($"{{\"code\":\"ABCD-EFGH-JKMN\",\"scopeId\":\"{ScopeId}\"}}", handler.Body);
        Assert.Equal(string.Empty, handler.Query);
        Assert.Null(handler.Authorization);
    }

    [UnitFact]
    public async Task GivenACodeHeimdallWouldNotAccept_WhenChecked_ThenNotValidWithNoExpiryIsReturned()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK,
            "{\"data\":{\"valid\":false,\"expiresAt\":null}}"));

        var result = await Gateway(handler).CheckInvitationCodeAsync(
            "ABCD-EFGH-JKMN", ScopeId, CancellationToken.None);

        Assert.Equal(HeimdallAuthOutcome.Succeeded, result.Outcome);
        Assert.Equal(new HeimdallInvitationCheckResult(false, null), result.Data);
    }

    [UnitTheory]
    [InlineData(HttpStatusCode.BadRequest, HeimdallAuthOutcome.InvalidRequest)]
    [InlineData(HttpStatusCode.TooManyRequests, HeimdallAuthOutcome.RateLimited)]
    [InlineData(HttpStatusCode.InternalServerError, HeimdallAuthOutcome.Unavailable)]
    public async Task GivenHeimdallRefusesACheck_WhenForwarded_ThenTheOutcomeIsMapped(
        HttpStatusCode status, HeimdallAuthOutcome expected)
    {
        var handler = new RecordingHandler(_ => Json(status, "{\"errors\":[\"upstream\"]}"));

        var result = await Gateway(handler).CheckInvitationCodeAsync(
            "ABCD-EFGH-JKMN", ScopeId, CancellationToken.None);

        Assert.Equal(expected, result.Outcome);
        Assert.Null(result.Data);
    }

    [UnitTheory]
    [InlineData("Closed")]
    [InlineData("InviteOnly")]
    [InlineData("OpenWithInvites")]
    [InlineData("OpenWithoutInvites")]
    public async Task GivenARegistrationModeLookup_WhenForwarded_ThenTheScopeIsAQueryParameterAndTheModeIsParsed(
        string mode)
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, $"{{\"data\":{{\"mode\":\"{mode}\"}}}}"));

        var result = await Gateway(handler).GetRegistrationModeAsync(ScopeId, CancellationToken.None);

        Assert.Equal(HeimdallAuthOutcome.Succeeded, result.Outcome);
        Assert.Equal(new HeimdallRegistrationModeResult(Enum.Parse<RegistrationMode>(mode)), result.Data);
        Assert.Equal(HttpMethod.Get, handler.Method);
        Assert.Equal("/api/auth/registration-mode", handler.Path);
        Assert.Equal($"?scopeId={ScopeId}", handler.Query);
        Assert.Equal(string.Empty, handler.Body);
        Assert.Null(handler.Authorization);
    }

    [UnitTheory]
    [InlineData("{\"data\":{}}")]
    [InlineData("{\"data\":{\"mode\":null}}")]
    [InlineData("{\"data\":{\"mode\":\" \"}}")]
    public async Task GivenARegistrationModeWithoutAMode_WhenForwarded_ThenItIsUnavailable(string body)
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, body));

        var result = await Gateway(handler).GetRegistrationModeAsync(ScopeId, CancellationToken.None);

        Assert.Equal(HeimdallAuthOutcome.Unavailable, result.Outcome);
        Assert.Null(result.Data);
    }

    [UnitTheory]
    [InlineData("Open")]
    [InlineData("inviteonly")]
    [InlineData("Invite Only")]
    [InlineData(" InviteOnly ")]
    [InlineData("OpenToEveryone")]
    [InlineData("1")]
    [InlineData("Closed, InviteOnly")]
    public async Task GivenARegistrationModeFortunaDoesNotKnow_WhenForwarded_ThenItIsUnavailable(string mode)
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, $"{{\"data\":{{\"mode\":\"{mode}\"}}}}"));

        var result = await Gateway(handler).GetRegistrationModeAsync(ScopeId, CancellationToken.None);

        Assert.Equal(HeimdallAuthOutcome.Unavailable, result.Outcome);
        Assert.Null(result.Data);
    }

    [UnitFact]
    public async Task GivenSignUpsThatCannotReachHeimdall_WhenLogged_ThenNeitherTheLineNorItsExceptionCarriesTheCode()
    {
        var logger = new ListLogger();
        var gateway = new HeimdallAuthGateway(
            new HttpClient(new ThrowingHandler("SECRET-CODE-5 offline"))
            {
                BaseAddress = new Uri("https://heimdall.example.test/")
            },
            logger);

        await gateway.RegisterAsync(
            "New Person", "new@example.test", "a-long-secret", ScopeId, "SECRET-CODE-5", CancellationToken.None);
        await gateway.GoogleSignInAsync("id-token", ScopeId, "SECRET-CODE-5", CancellationToken.None);

        Assert.Equal(2, logger.Entries.Count);
        Assert.DoesNotContain("SECRET-CODE", string.Join(' ', logger.Messages), StringComparison.Ordinal);
    }

    [UnitFact]
    public async Task GivenInvitationRequestsThatFail_WhenLogged_ThenTheCodeIsNotWritten()
    {
        var logger = new ListLogger();
        var gateway = new HeimdallAuthGateway(
            new HttpClient(new RecordingHandler(_ => Json(HttpStatusCode.BadRequest,
                "{\"errors\":[\"This invitation code is not valid.\"]}")))
            {
                BaseAddress = new Uri("https://heimdall.example.test/")
            },
            logger);

        await gateway.RegisterAsync(
            "New Person", "new@example.test", "a-long-secret", ScopeId, "SECRET-CODE-1", CancellationToken.None);
        await gateway.GoogleSignInAsync("id-token", ScopeId, "SECRET-CODE-2", CancellationToken.None);
        await gateway.CheckInvitationCodeAsync("SECRET-CODE-3", ScopeId, CancellationToken.None);
        var log = string.Join(' ', logger.Messages);

        Assert.Equal(3, logger.Entries.Count);
        Assert.DoesNotContain("SECRET-CODE", log, StringComparison.Ordinal);
        Assert.DoesNotContain("This invitation code is not valid.", log, StringComparison.Ordinal);
    }

    [UnitFact]
    public async Task GivenHeimdallIsUnreachable_WhenACodeIsChecked_ThenUnavailableIsReturnedAndTheCodeIsNotLogged()
    {
        var logger = new ListLogger();
        var gateway = new HeimdallAuthGateway(
            new HttpClient(new ThrowingHandler("SECRET-CODE-4 offline"))
            {
                BaseAddress = new Uri("https://heimdall.example.test/")
            },
            logger);

        var result = await gateway.CheckInvitationCodeAsync("SECRET-CODE-4", ScopeId, CancellationToken.None);

        Assert.Equal(HeimdallAuthOutcome.Unavailable, result.Outcome);
        Assert.DoesNotContain("SECRET-CODE", string.Join(' ', logger.Messages), StringComparison.Ordinal);
    }

    [UnitFact]
    public async Task GivenHeimdallRateLimitsALogin_WhenForwarded_ThenRateLimitedIsReturned()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.TooManyRequests, "{}"));

        var result = await Gateway(handler).LoginAsync(
            "user@example.test", "credential", ScopeId, CancellationToken.None);

        Assert.Equal(HeimdallAuthOutcome.RateLimited, result.Outcome);
        Assert.Null(result.Data);
    }

    [UnitFact]
    public async Task GivenHeimdallRateLimitsARegistration_WhenForwarded_ThenRateLimitedIsReturned()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.TooManyRequests, "{}"));

        var result = await Gateway(handler).RegisterAsync(
            "New Person", "new@example.test", "a-long-secret", ScopeId, null, CancellationToken.None);

        Assert.Equal(HeimdallAuthOutcome.RateLimited, result.Outcome);
    }

    [UnitFact]
    public async Task GivenHeimdallRateLimitsAVerification_WhenForwarded_ThenRateLimitedIsReturned()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.TooManyRequests, "{}"));

        var result = await Gateway(handler).VerifyEmailAsync("t", "pw", CancellationToken.None);

        Assert.Equal(HeimdallAuthOutcome.RateLimited, result.Outcome);
    }

    [UnitFact]
    public async Task GivenConfirmationPassword_WhenVerifyingEmail_ThenExactShapeIsUsed()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, "{\"data\":{}}"));

        var result = await Gateway(handler).VerifyEmailAsync("t", "pw", CancellationToken.None);

        Assert.Equal(HeimdallAuthOutcome.Succeeded, result.Outcome);
        Assert.Equal("/api/auth/verify-email", handler.Path);
        Assert.Equal(HttpMethod.Post, handler.Method);
        Assert.Equal("{\"token\":\"t\",\"password\":\"pw\"}", handler.Body);
        Assert.Null(handler.Authorization);
    }

    [UnitTheory]
    [InlineData(HttpStatusCode.UnprocessableEntity, HeimdallAuthOutcome.PasswordRequired)]
    [InlineData(HttpStatusCode.Unauthorized, HeimdallAuthOutcome.Rejected)]
    [InlineData(HttpStatusCode.Forbidden, HeimdallAuthOutcome.Unavailable)]
    [InlineData(HttpStatusCode.BadRequest, HeimdallAuthOutcome.InvalidRequest)]
    [InlineData(HttpStatusCode.InternalServerError, HeimdallAuthOutcome.Unavailable)]
    public async Task GivenHeimdallRefusesAVerification_WhenForwarded_ThenTheOutcomeIsMapped(
        HttpStatusCode status, HeimdallAuthOutcome expected)
    {
        var handler = new RecordingHandler(_ => Json(status, "{\"errors\":[\"upstream\"]}"));

        var result = await Gateway(handler).VerifyEmailAsync("t", "pw", CancellationToken.None);

        Assert.Equal(expected, result.Outcome);
    }

    [UnitFact]
    public async Task GivenUnprocessableOnPasswordReset_WhenForwarded_ThenItIsStillUnavailable()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.UnprocessableEntity, "{}"));

        var result = await Gateway(handler).ResetPasswordAsync("t", "new-password", CancellationToken.None);

        Assert.Equal(HeimdallAuthOutcome.Unavailable, result.Outcome);
    }

    [UnitFact]
    public async Task GivenAVerificationThatFails_WhenLogged_ThenThePasswordIsNotWritten()
    {
        var logger = new ListLogger();
        var gateway = new HeimdallAuthGateway(
            new HttpClient(new RecordingHandler(_ => Json(HttpStatusCode.InternalServerError, "{}")))
            {
                BaseAddress = new Uri("https://heimdall.example.test/")
            },
            logger);

        await gateway.VerifyEmailAsync("verify-token", "sign-up-secret", CancellationToken.None);
        var log = string.Join(' ', logger.Messages);

        Assert.DoesNotContain("sign-up-secret", log, StringComparison.Ordinal);
        Assert.DoesNotContain("verify-token", log, StringComparison.Ordinal);
        Assert.Contains("500", log, StringComparison.Ordinal);
    }

    [UnitFact]
    public async Task GivenForbiddenOnGoogleSignIn_WhenForwarded_ThenItIsStillRejectedNotClosed()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.Forbidden, "{\"errors\":[\"off\"]}"));

        var result = await Gateway(handler).GoogleSignInAsync("id-token", ScopeId, null, CancellationToken.None);

        Assert.Equal(HeimdallAuthOutcome.Rejected, result.Outcome);
    }

    [UnitFact]
    public async Task GivenARegistrationThatFails_WhenLogged_ThenThePasswordIsNotWritten()
    {
        var logger = new ListLogger();
        var gateway = new HeimdallAuthGateway(
            new HttpClient(new RecordingHandler(_ => Json(HttpStatusCode.InternalServerError, "{}")))
            {
                BaseAddress = new Uri("https://heimdall.example.test/")
            },
            logger);

        await gateway.RegisterAsync(
            "New Person", "new@example.test", "a-long-secret", ScopeId, null, CancellationToken.None);
        var log = string.Join(' ', logger.Messages);

        Assert.DoesNotContain("a-long-secret", log, StringComparison.Ordinal);
        Assert.DoesNotContain("new@example.test", log, StringComparison.Ordinal);
    }

    [UnitFact]
    public async Task GivenPasswordReset_WhenForwarded_ThenExactRequestShapeIsUsed()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, "{\"data\":{}}"));

        await Gateway(handler).ResetPasswordAsync(
            "reset-token", "new-password", CancellationToken.None);

        Assert.Equal("/api/auth/password-reset", handler.Path);
        Assert.Contains("\"token\":\"reset-token\"", handler.Body, StringComparison.Ordinal);
        Assert.Contains("\"newPassword\":\"new-password\"", handler.Body, StringComparison.Ordinal);
        Assert.Null(handler.Authorization);
    }

    [UnitFact]
    public async Task GivenAuthenticatedStatusRequest_WhenForwarded_ThenGetAndBearerAreUsed()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK,
            "{\"data\":{\"isActive\":true,\"appEnabled\":true,\"emailEnabled\":false,\"remainingRecoveryCodes\":7}}"));

        var result = await Gateway(handler).GetTwoFactorStatusAsync(
            "bearer-token", CancellationToken.None);

        Assert.Equal(HttpMethod.Get, handler.Method);
        Assert.Equal("/api/auth/2fa", handler.Path);
        Assert.Equal(7, result.Data?.RemainingRecoveryCodes);
        Assert.Equal(new AuthenticationHeaderValue("Bearer", "bearer-token"), handler.Authorization);
        Assert.Empty(handler.Body);
    }

    [UnitFact]
    public async Task GivenTwoFactorSetup_WhenForwarded_ThenSetupPayloadIsPreserved()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK,
            "{\"data\":{\"otpAuthUri\":\"otpauth://totp/Fortuna\",\"emailCodeSent\":true}}"));

        var result = await Gateway(handler).EnableTwoFactorAsync(
            ["App", "Email"], "bearer-token", CancellationToken.None);

        Assert.Equal("otpauth://totp/Fortuna", result.Data?.OtpAuthUri);
        Assert.Contains("\"methods\":[\"App\",\"Email\"]", handler.Body, StringComparison.Ordinal);
    }

    [UnitFact]
    public async Task GivenTwoFactorConfirmation_WhenForwarded_ThenOneTimeCodesArePreserved()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK,
            "{\"data\":{\"enabled\":true,\"recoveryCodes\":[\"one\",\"two\"]}}"));

        var result = await Gateway(handler).ConfirmTwoFactorAsync(
            "123456", null, "bearer-token", CancellationToken.None);

        Assert.True(result.Data?.Enabled);
        Assert.Equal(["one", "two"], result.Data?.RecoveryCodes);
        Assert.Contains("\"appCode\":\"123456\"", handler.Body, StringComparison.Ordinal);
    }

    [UnitFact]
    public async Task GivenTwoFactorDisable_WhenForwarded_ThenSecretsAreOnlyInTlsRequest()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK,
            "{\"data\":{\"disabled\":true}}"));

        var result = await Gateway(handler).DisableTwoFactorAsync(
            "password", null, "recovery-code", "bearer-token", CancellationToken.None);

        Assert.True(result.Data?.Disabled);
        Assert.Contains("\"password\":\"password\"", handler.Body, StringComparison.Ordinal);
        Assert.Contains("\"recoveryCode\":\"recovery-code\"", handler.Body, StringComparison.Ordinal);
        Assert.Equal(new AuthenticationHeaderValue("Bearer", "bearer-token"), handler.Authorization);
    }

    [UnitFact]
    public async Task GivenRecoveryCodeRegeneration_WhenForwarded_ThenCodesArePreserved()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK,
            "{\"data\":{\"recoveryCodes\":[\"new-code\"]}}"));

        var result = await Gateway(handler).RegenerateRecoveryCodesAsync(
            "123456", null, "bearer-token", CancellationToken.None);

        Assert.Equal(["new-code"], result.Data?.RecoveryCodes);
        Assert.Equal("/api/auth/2fa/recovery-codes/regenerate", handler.Path);
    }

    [UnitFact]
    public async Task GivenUpstreamFailure_WhenCredentialSent_ThenLogContainsNoSecretOrResponseBody()
    {
        var logger = new ListLogger();
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.InternalServerError,
            "{\"errors\":[\"upstream-sensitive-detail\"]}"));
        var gateway = new HeimdallAuthGateway(
            new HttpClient(handler) { BaseAddress = new Uri("https://heimdall.example.test/") },
            logger);

        await gateway.ResetPasswordAsync(
            "reset-token", "new-password", CancellationToken.None);
        var log = string.Join(' ', logger.Messages);

        Assert.DoesNotContain("reset-token", log, StringComparison.Ordinal);
        Assert.DoesNotContain("new-password", log, StringComparison.Ordinal);
        Assert.DoesNotContain("upstream-sensitive-detail", log, StringComparison.Ordinal);
        Assert.Contains("500", log, StringComparison.Ordinal);
    }

    [UnitFact]
    public async Task GivenThePrivateNetworkGuardRefuses_WhenLogged_ThenTheRefusalIsNamedWithoutTheAddress()
    {
        // The app's plain-HTTP transport to a public address: the connector refuses, and the handler
        // wraps that refusal in its own exception, with the host and port in the outer message.
        var logger = new ListLogger();
        using var handler = new SocketsHttpHandler { ConnectCallback = PrivateNetworkConnector.ConnectAsync };
        var gateway = new HeimdallAuthGateway(
            new HttpClient(handler) { BaseAddress = new Uri("http://203.0.113.10/") },
            logger);

        var result = await gateway.LoginAsync("user@example.test", "password", ScopeId, CancellationToken.None);

        Assert.Equal(HeimdallAuthOutcome.Unavailable, result.Outcome);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(PrivateNetworkRefusedTemplate, entry.Template);
        Assert.Contains(PrivateNetworkConnector.RefusedMessage, entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("203.0.113.10", entry.Message, StringComparison.Ordinal);
    }

    [UnitFact]
    public async Task GivenTheRefusalIsTheExceptionItself_WhenLogged_ThenTheRefusalIsNamed()
    {
        var logger = new ListLogger();
        var gateway = new HeimdallAuthGateway(
            new HttpClient(new ThrowingHandler(PrivateNetworkConnector.RefusedMessage))
            {
                BaseAddress = new Uri("http://heimdall-api.production:8080/")
            },
            logger);

        await gateway.LoginAsync("user@example.test", "password", ScopeId, CancellationToken.None);

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(PrivateNetworkRefusedTemplate, entry.Template);
        Assert.Contains(PrivateNetworkConnector.RefusedMessage, entry.Message, StringComparison.Ordinal);
    }

    [UnitFact]
    public async Task GivenAnyOtherTransportFailure_WhenLogged_ThenOnlyItsTypeIsNamed()
    {
        var logger = new ListLogger();
        var gateway = new HeimdallAuthGateway(
            new HttpClient(new ThrowingHandler()) { BaseAddress = new Uri("https://heimdall.example.test/") },
            logger);

        await gateway.LoginAsync("user@example.test", "password", ScopeId, CancellationToken.None);

        var entry = Assert.Single(logger.Entries);
        Assert.Equal("Heimdall request to {Path} could not be completed ({FailureType}).", entry.Template);
        Assert.DoesNotContain("offline", entry.Message, StringComparison.Ordinal);
    }

    private static HeimdallAuthGateway Gateway(HttpMessageHandler handler) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("https://heimdall.example.test/") });

    private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private static HttpResponseMessage WithRetryAfter(HttpResponseMessage response, string value)
    {
        response.Headers.TryAddWithoutValidation("Retry-After", value);

        return response;
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> response)
        : HttpMessageHandler
    {
        public string Path { get; private set; } = string.Empty;
        public string Query { get; private set; } = string.Empty;
        public string Body { get; private set; } = string.Empty;
        public AuthenticationHeaderValue? Authorization { get; private set; }
        public HttpMethod? Method { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Path = request.RequestUri!.AbsolutePath;
            Query = request.RequestUri.Query;
            Method = request.Method;
            Body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Authorization = request.Headers.Authorization;

            return response(request);
        }
    }

    private sealed class ThrowingHandler(string message = "offline") : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            throw new HttpRequestException(message);
    }

    private sealed class ListLogger : ILogger<HeimdallAuthGateway>
    {
        public List<(string? Template, string Message, string? Exception)> Entries { get; } = [];

        // The rendered line and, when one was logged with it, the exception's full text (message, inner
        // exceptions, stack): whatever a sink could write is what must not carry a secret.
        public IEnumerable<string> Messages =>
            Entries.Select(entry => entry.Exception is null ? entry.Message : $"{entry.Message} {entry.Exception}");

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var template = state is IEnumerable<KeyValuePair<string, object?>> values
                ? values.FirstOrDefault(value => value.Key == "{OriginalFormat}").Value as string
                : null;
            Entries.Add((template, formatter(state, exception), exception?.ToString()));
        }
    }
}
