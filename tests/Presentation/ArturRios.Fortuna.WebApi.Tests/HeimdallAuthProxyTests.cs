using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using ArturRios.Fortuna.Domain.Security;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Security;
using ArturRios.Fortuna.Shared.Users;
using ArturRios.Fortuna.WebApi.Security;
using ArturRios.Jwt;
using ArturRios.Util.Test.Attributes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace ArturRios.Fortuna.WebApi.Tests;

public sealed class HeimdallAuthProxyTests
{
    private const string Issuer = "heimdall-tests";
    private const string Audience = "fortuna-tests";
    private static readonly DateTimeOffset ExpiresAt = DateTimeOffset.Parse("2026-09-09T13:00:00Z");
    private static readonly Guid ConfiguredScope = Guid.Parse("00000000-0000-0000-0000-000000000076");
    private static readonly Guid OtherScope = Guid.Parse("11111111-2222-3333-4444-555555555555");

    [FunctionalFact]
    public async Task GivenValidCredentials_WhenLoggingIn_ThenTokenShapeIsReturnedAndCredentialIsNotEchoed()
    {
        var gateway = new StubGateway
        {
            LoginResult = new(HeimdallAuthOutcome.Succeeded,
                new("issued", ExpiresAt, true, false, null, null))
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/auth/login", new
        {
            email = "user@example.test",
            password = "never-return-this"
        });
        var body = await response.Content.ReadAsStringAsync();
        var envelope = await response.Content.ReadFromJsonAsync<LoginEnvelope>();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("issued", envelope?.Data?.Token);
        Assert.Equal(ExpiresAt, envelope?.Data?.ExpiresAt);
        Assert.DoesNotContain("never-return-this", body, StringComparison.Ordinal);
    }

    [FunctionalFact]
    public async Task GivenTwoFactorAccount_WhenLoggingIn_ThenChallengeIsReturnedInsteadOfToken()
    {
        var gateway = new StubGateway
        {
            LoginResult = new(HeimdallAuthOutcome.Succeeded,
                new(null, null, null, true, "challenge", ["App", "Email"]))
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/auth/login", new
        {
            email = "user@example.test",
            password = "secret-in-transit"
        });
        var envelope = await response.Content.ReadFromJsonAsync<LoginEnvelope>();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(envelope?.Data?.RequiresTwoFactor);
        Assert.Equal("challenge", envelope?.Data?.ChallengeToken);
        Assert.Null(envelope?.Data?.Token);
    }

    [FunctionalTheory]
    [InlineData(HeimdallAuthOutcome.Rejected, HttpStatusCode.Unauthorized)]
    [InlineData(HeimdallAuthOutcome.Unavailable, HttpStatusCode.ServiceUnavailable)]
    public async Task GivenHeimdallFailure_WhenLoggingIn_ThenSafeStatusAndMessageAreReturned(
        HeimdallAuthOutcome outcome,
        HttpStatusCode expected)
    {
        var gateway = new StubGateway { LoginResult = new(outcome) };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/auth/login", new
        {
            email = "user@example.test",
            password = "secret-in-transit"
        });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(expected, response.StatusCode);
        Assert.DoesNotContain("secret-in-transit", body, StringComparison.Ordinal);
        Assert.DoesNotContain("upstream", body, StringComparison.OrdinalIgnoreCase);
    }

    [FunctionalTheory]
    [InlineData("", "credential", "Email")]
    [InlineData("not-an-email", "credential", "Email")]
    [InlineData("user@example.test", "", "Password")]
    public async Task GivenMalformedLogin_WhenLoggingIn_ThenBadRequestNamesField(
        string email,
        string password,
        string field)
    {
        var gateway = new StubGateway();
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/auth/login", new { email, password });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(field, body, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, gateway.LoginCalls);
    }

    [FunctionalFact]
    public async Task GivenValidGoogleIdentity_WhenSigningIn_ThenTokenIsReturned()
    {
        var gateway = new StubGateway
        {
            GoogleResult = new(HeimdallAuthOutcome.Succeeded,
                new("google-token", ExpiresAt, true))
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/auth/google", new
        {
            idToken = "google-id-token"
        });
        var envelope = await response.Content.ReadFromJsonAsync<GoogleEnvelope>();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("google-token", envelope?.Data?.Token);
    }

    [FunctionalFact]
    public async Task GivenValidSecondFactor_WhenVerifying_ThenFullTokenIsReturned()
    {
        var gateway = new StubGateway
        {
            TwoFactorResult = new(HeimdallAuthOutcome.Succeeded,
                new("full-token", ExpiresAt, true))
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/auth/2fa/verify", new
        {
            challengeToken = "challenge",
            code = "123456"
        });
        var envelope = await response.Content.ReadFromJsonAsync<TwoFactorEnvelope>();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("full-token", envelope?.Data?.Token);
    }

    [FunctionalFact]
    public async Task GivenEveryChallengeOutcome_WhenResendingTheCode_ThenResponsesAreIndistinguishable()
    {
        // Given — the four cases a caller must not be able to tell apart: a real challenge, an
        // unknown or forged one, an expired one, and one naming a person with no email method.
        HeimdallAuthOutcome[] outcomes =
        [
            HeimdallAuthOutcome.Succeeded,
            HeimdallAuthOutcome.Rejected,
            HeimdallAuthOutcome.NotFound,
            HeimdallAuthOutcome.InvalidRequest,
            HeimdallAuthOutcome.Conflict
        ];
        var answers = new List<(HttpStatusCode Status, string Body)>();

        // When
        foreach (var outcome in outcomes)
        {
            var gateway = new StubGateway
            {
                ResendResult = new(
                    outcome,
                    outcome == HeimdallAuthOutcome.Succeeded ? new object() : null)
            };
            await using var factory = CreateFactory(gateway);
            using var client = factory.CreateClient();

            var response = await client.PostAsJsonAsync("/api/auth/2fa/challenge/resend", new
            {
                challengeToken = "challenge"
            });
            answers.Add((response.StatusCode, WithoutTimestamp(await response.Content.ReadAsStringAsync())));
            Assert.Equal("challenge", gateway.ResendChallengeToken);
        }

        // Then — every answer is the same one, down to the body. This is the property the whole
        // operation exists to hold, and the one most easily lost in a later refactor.
        Assert.All(answers, answer => Assert.Equal(HttpStatusCode.OK, answer.Status));
        Assert.Single(answers.Select(answer => answer.Body).Distinct());
        Assert.Contains(
            HeimdallAuthMessages.ChallengeCodeResent,
            answers[0].Body,
            StringComparison.Ordinal);
    }

    [FunctionalFact]
    public async Task GivenNoChallengeToken_WhenResendingTheCode_ThenBadRequestNamesTheField()
    {
        // Given
        var gateway = new StubGateway();
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        // When
        var response = await client.PostAsJsonAsync("/api/auth/2fa/challenge/resend", new
        {
            challengeToken = string.Empty
        });
        var body = await response.Content.ReadAsStringAsync();

        // Then — a malformed request is refused before Heimdall is reached (UC-77 AF-07).
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(
            HeimdallAuthMessages.ChallengeTokenRequired,
            body,
            StringComparison.Ordinal);
        Assert.Null(gateway.ResendChallengeToken);
    }

    [FunctionalFact]
    public async Task GivenIdentityServiceIsDown_WhenResendingTheCode_ThenServiceUnavailableIsReturned()
    {
        // Given
        var gateway = new StubGateway
        {
            ResendResult = new(HeimdallAuthOutcome.Unavailable)
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        // When
        var response = await client.PostAsJsonAsync("/api/auth/2fa/challenge/resend", new
        {
            challengeToken = "challenge"
        });

        // Then — UC-77 AF-06; unavailability discloses nothing about any account.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenNoBearerToken_WhenResendingTheCode_ThenTheRouteIsStillReachable()
    {
        // Given — a caller holding a challenge has no bearer token by definition (FR-SE-04),
        // so this route must not sit behind authentication the way the rest of /2fa does.
        var gateway = new StubGateway
        {
            ResendResult = new(HeimdallAuthOutcome.Succeeded, new object())
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        // When
        var response = await client.PostAsJsonAsync("/api/auth/2fa/challenge/resend", new
        {
            challengeToken = "challenge"
        });

        // Then
        Assert.NotEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenWrongOrSpentSecondFactor_WhenVerifying_ThenUnauthorizedIsReturned()
    {
        var gateway = new StubGateway
        {
            TwoFactorResult = new(HeimdallAuthOutcome.Rejected)
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/auth/2fa/verify", new
        {
            challengeToken = "challenge",
            recoveryCode = "spent-code"
        });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains(HeimdallAuthMessages.TwoFactorRejected, body, StringComparison.Ordinal);
        Assert.DoesNotContain("spent-code", body, StringComparison.Ordinal);
    }

    [FunctionalFact]
    public async Task GivenNoBearerToken_WhenSigningOut_ThenUnauthorizedIsReturnedWithoutCallingHeimdall()
    {
        var gateway = new StubGateway();
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.PostAsync("/api/auth/google/sign-out", null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(gateway.SignOutToken);
    }

    [FunctionalFact]
    public async Task GivenValidBearerToken_WhenSigningOut_ThenSameTokenIsForwarded()
    {
        var gateway = new StubGateway
        {
            SignOutResult = new(HeimdallAuthOutcome.Succeeded, new object())
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();
        var token = Token();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await client.PostAsync("/api/auth/google/sign-out", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(token, gateway.SignOutToken);
    }

    [FunctionalFact]
    public async Task GivenAnyAddress_WhenRequestingRecovery_ThenEnumerationSafeSuccessIsReturned()
    {
        var gateway = new StubGateway
        {
            EmptyResult = new(HeimdallAuthOutcome.Succeeded, new object())
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/auth/password-recovery", new
        {
            email = "unknown@example.test"
        });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("unknown@example.test", gateway.RecoveryRequest?.Email);
        Assert.Equal(Guid.Parse("00000000-0000-0000-0000-000000000076"),
            gateway.RecoveryRequest?.ScopeId);
        Assert.DoesNotContain("unknown", body, StringComparison.OrdinalIgnoreCase);
    }

    [FunctionalTheory]
    [InlineData(HeimdallAuthOutcome.InvalidRequest, HttpStatusCode.BadRequest)]
    [InlineData(HeimdallAuthOutcome.Unavailable, HttpStatusCode.ServiceUnavailable)]
    public async Task GivenHeimdallFailure_WhenResettingPassword_ThenSafeStatusIsReturned(
        HeimdallAuthOutcome outcome, HttpStatusCode expected)
    {
        var gateway = new StubGateway { EmptyResult = new(outcome) };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/auth/password-reset", new
        {
            token = "reset-token",
            newPassword = "new-secret"
        });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(expected, response.StatusCode);
        Assert.DoesNotContain("reset-token", body, StringComparison.Ordinal);
        Assert.DoesNotContain("new-secret", body, StringComparison.Ordinal);
    }

    [FunctionalFact]
    public async Task GivenValidVerificationToken_WhenVerifyingEmail_ThenSuccessIsReturned()
    {
        var gateway = new StubGateway
        {
            EmptyResult = new(HeimdallAuthOutcome.Succeeded, new object())
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/auth/verify-email", new
        {
            token = "verification-token"
        });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain("verification-token", body, StringComparison.Ordinal);
    }

    [FunctionalFact]
    public async Task GivenConfirmationPassword_WhenVerifyingEmail_ThenGatewayReceivesItAndBodyNeverEchoesIt()
    {
        var gateway = new StubGateway
        {
            EmptyResult = new(HeimdallAuthOutcome.Succeeded, new object())
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/auth/verify-email", new
        {
            token = "verification-token",
            password = "sign-up-secret"
        });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(("verification-token", "sign-up-secret"), gateway.VerifyEmailRequest);
        Assert.DoesNotContain("sign-up-secret", body, StringComparison.Ordinal);
    }

    [FunctionalFact]
    public async Task GivenNoConfirmationPassword_WhenVerifyingEmail_ThenGatewayReceivesNull()
    {
        var gateway = new StubGateway
        {
            EmptyResult = new(HeimdallAuthOutcome.Succeeded, new object())
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        await client.PostAsJsonAsync("/api/auth/verify-email", new { token = "verification-token" });

        Assert.Equal(("verification-token", (string?)null), gateway.VerifyEmailRequest);
    }

    [FunctionalTheory]
    [InlineData(HeimdallAuthOutcome.PasswordRequired, HttpStatusCode.UnprocessableEntity,
        HeimdallAuthMessages.ConfirmationPasswordRequired)]
    [InlineData(HeimdallAuthOutcome.Rejected, HttpStatusCode.Unauthorized,
        HeimdallAuthMessages.ConfirmationPasswordIncorrect)]
    public async Task GivenPasswordProblem_WhenVerifyingEmail_ThenStatusAndMessageAreReturned(
        HeimdallAuthOutcome outcome, HttpStatusCode expected, string message)
    {
        var gateway = new StubGateway { EmptyResult = new(outcome) };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/auth/verify-email", new
        {
            token = "verification-token",
            password = "sign-up-secret"
        });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(expected, response.StatusCode);
        Assert.Contains(message, body, StringComparison.Ordinal);
        Assert.DoesNotContain("sign-up-secret", body, StringComparison.Ordinal);
        Assert.DoesNotContain("verification-token", body, StringComparison.Ordinal);
    }

    [FunctionalFact]
    public async Task GivenInvalidVerificationToken_WhenVerifyingEmail_ThenBadRequestIsReturned()
    {
        var gateway = new StubGateway
        {
            EmptyResult = new(HeimdallAuthOutcome.InvalidRequest)
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/auth/verify-email", new
        {
            token = "expired-token"
        });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain("expired-token", body, StringComparison.Ordinal);
    }

    [FunctionalFact]
    public async Task GivenMalformedCredentialRequest_WhenSubmitted_ThenBadRequestDoesNotCallHeimdall()
    {
        var gateway = new StubGateway();
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/auth/password-recovery", new
        {
            email = "not-an-address"
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, gateway.RecoveryCalls);
    }

    [FunctionalFact]
    public async Task GivenNoBearerToken_WhenManagingTwoFactor_ThenUnauthorizedPreventsGatewayCall()
    {
        var gateway = new StubGateway();
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        using var status = await client.GetAsync("/api/auth/2fa");
        using var resend = await client.PostAsync("/api/auth/resend-verification", null);

        Assert.Equal(HttpStatusCode.Unauthorized, status.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, resend.StatusCode);
        Assert.Null(gateway.AuthenticatedToken);
    }

    [FunctionalFact]
    public async Task GivenAuthenticatedCaller_WhenRequestingStatus_ThenConfigurationIsReturned()
    {
        var gateway = new StubGateway
        {
            StatusResult = new(HeimdallAuthOutcome.Succeeded, new(true, true, true, 9))
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();
        var token = Token();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await client.GetAsync("/api/auth/2fa");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"isActive\":true", body, StringComparison.Ordinal);
        Assert.Contains("\"remainingRecoveryCodes\":9", body, StringComparison.Ordinal);
        Assert.Equal(token, gateway.AuthenticatedToken);
    }

    [FunctionalFact]
    public async Task GivenAuthenticatedCaller_WhenResendingVerification_ThenBearerIsForwarded()
    {
        var gateway = new StubGateway
        {
            EmptyResult = new(HeimdallAuthOutcome.Succeeded, new object())
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();
        var token = Token();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await client.PostAsync("/api/auth/resend-verification", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(token, gateway.AuthenticatedToken);
    }

    [FunctionalFact]
    public async Task GivenSelectedMethods_WhenEnablingTwoFactor_ThenSetupPayloadIsReturned()
    {
        var gateway = new StubGateway
        {
            SetupResult = new(HeimdallAuthOutcome.Succeeded,
                new("otpauth://totp/Fortuna", true))
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", Token());

        var response = await client.PostAsJsonAsync("/api/auth/2fa/enable", new
        {
            methods = new[] { "App", "Email" }
        });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("otpauth://totp/Fortuna", body, StringComparison.Ordinal);
        Assert.Contains("\"emailCodeSent\":true", body, StringComparison.Ordinal);
    }

    [FunctionalFact]
    public async Task GivenValidConfirmation_WhenConfirmingTwoFactor_ThenCodesAreReturnedOnce()
    {
        var gateway = new StubGateway
        {
            RecoveryCodesResult = new(HeimdallAuthOutcome.Succeeded,
                new(true, ["one-time-a", "one-time-b"]))
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", Token());

        var response = await client.PostAsJsonAsync("/api/auth/2fa/confirm", new
        {
            appCode = "123456"
        });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("one-time-a", body, StringComparison.Ordinal);
        Assert.Contains("one-time-b", body, StringComparison.Ordinal);
        Assert.DoesNotContain("123456", body, StringComparison.Ordinal);
    }

    [FunctionalFact]
    public async Task GivenWrongFactor_WhenConfirmingTwoFactor_ThenUnauthorizedDoesNotEchoIt()
    {
        var gateway = new StubGateway
        {
            RecoveryCodesResult = new(HeimdallAuthOutcome.Rejected)
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", Token());

        var response = await client.PostAsJsonAsync("/api/auth/2fa/confirm", new
        {
            emailCode = "wrong-factor"
        });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.DoesNotContain("wrong-factor", body, StringComparison.Ordinal);
    }

    [FunctionalFact]
    public async Task GivenNoConfirmationCode_WhenConfirmingTwoFactor_ThenBadRequestAvoidsHeimdall()
    {
        var gateway = new StubGateway();
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", Token());

        var response = await client.PostAsJsonAsync("/api/auth/2fa/confirm", new { });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(gateway.AuthenticatedToken);
    }

    [FunctionalTheory]
    [InlineData(HeimdallAuthOutcome.Rejected, HttpStatusCode.Unauthorized)]
    [InlineData(HeimdallAuthOutcome.NotFound, HttpStatusCode.NotFound)]
    [InlineData(HeimdallAuthOutcome.Unavailable, HttpStatusCode.ServiceUnavailable)]
    public async Task GivenDisableFailure_WhenDisablingTwoFactor_ThenSafeStatusIsReturned(
        HeimdallAuthOutcome outcome, HttpStatusCode expected)
    {
        var gateway = new StubGateway { DisabledResult = new(outcome) };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", Token());

        var response = await client.PostAsJsonAsync("/api/auth/2fa/disable", new
        {
            password = "current-secret",
            recoveryCode = "one-time-secret"
        });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(expected, response.StatusCode);
        Assert.DoesNotContain("current-secret", body, StringComparison.Ordinal);
        Assert.DoesNotContain("one-time-secret", body, StringComparison.Ordinal);
    }

    [FunctionalFact]
    public async Task GivenValidPasswordAndFactor_WhenDisablingTwoFactor_ThenSuccessIsReturned()
    {
        var gateway = new StubGateway
        {
            DisabledResult = new(HeimdallAuthOutcome.Succeeded, new(true))
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", Token());

        var response = await client.PostAsJsonAsync("/api/auth/2fa/disable", new
        {
            password = "current-secret",
            code = "123456"
        });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"disabled\":true", body, StringComparison.Ordinal);
        Assert.DoesNotContain("current-secret", body, StringComparison.Ordinal);
        Assert.DoesNotContain("123456", body, StringComparison.Ordinal);
    }

    [FunctionalFact]
    public async Task GivenActiveTwoFactor_WhenRegeneratingCodes_ThenReplacementCodesAreReturned()
    {
        var gateway = new StubGateway
        {
            RecoveryCodesResult = new(HeimdallAuthOutcome.Succeeded,
                new(null, ["replacement-code"]))
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", Token());

        var response = await client.PostAsJsonAsync(
            "/api/auth/2fa/recovery-codes/regenerate", new { code = "123456" });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("replacement-code", body, StringComparison.Ordinal);
        Assert.DoesNotContain("123456", body, StringComparison.Ordinal);
    }

    [FunctionalFact]
    public async Task GivenNoActiveTwoFactor_WhenRegeneratingCodes_ThenNotFoundIsReturned()
    {
        var gateway = new StubGateway
        {
            RecoveryCodesResult = new(HeimdallAuthOutcome.NotFound)
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", Token());

        var response = await client.PostAsJsonAsync(
            "/api/auth/2fa/recovery-codes/regenerate", new { code = "123456" });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenTooManyRecoveryRequests_WhenSubmitted_ThenRateLimitIsReturned()
    {
        var gateway = new StubGateway();
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        HttpResponseMessage? response = null;
        for (var attempt = 0; attempt < 11; attempt++)
        {
            response?.Dispose();
            response = await client.PostAsJsonAsync("/api/auth/password-recovery", new
            {
                email = "user@example.test"
            });
        }

        using (response)
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, response!.StatusCode);
        }
    }

    [FunctionalFact]
    public async Task GivenTooManyAnonymousAttempts_WhenLoggingIn_ThenRateLimitIsReturned()
    {
        var gateway = new StubGateway();
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        HttpResponseMessage? response = null;
        for (var attempt = 0; attempt < 11; attempt++)
        {
            response?.Dispose();
            response = await client.PostAsJsonAsync("/api/auth/login", new
            {
                email = "user@example.test",
                password = "credential"
            });
        }

        using (response)
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, response!.StatusCode);
        }
    }

    [FunctionalFact]
    public async Task GivenAnyAddress_WhenRegistering_ThenAcceptedWithTheGenericMessageAndConfiguredScope()
    {
        var gateway = new StubGateway
        {
            RegisterResult = new(HeimdallAuthOutcome.Succeeded, new HeimdallRegistrationResult(false))
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/auth/register", new
        {
            name = "New Person",
            email = "new@example.test",
            password = "never-return-this"
        });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Contains(HeimdallAuthMessages.RegistrationRequested, body, StringComparison.Ordinal);
        Assert.Equal(("New Person", "new@example.test", Guid.Parse("00000000-0000-0000-0000-000000000076")),
            gateway.RegisterRequest);
        Assert.DoesNotContain("never-return-this", body, StringComparison.Ordinal);
    }

    [FunctionalTheory]
    [InlineData(HeimdallAuthOutcome.Closed, HttpStatusCode.Forbidden)]
    [InlineData(HeimdallAuthOutcome.Unavailable, HttpStatusCode.ServiceUnavailable)]
    [InlineData(HeimdallAuthOutcome.InvalidRequest, HttpStatusCode.BadRequest)]
    public async Task GivenHeimdallRefuses_WhenRegistering_ThenTheMappedStatusIsReturned(
        HeimdallAuthOutcome outcome, HttpStatusCode expected)
    {
        var gateway = new StubGateway { RegisterResult = new(outcome) };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/auth/register", new
        {
            name = "New Person",
            email = "new@example.test",
            password = "a-long-secret"
        });

        Assert.Equal(expected, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenHeimdallRateLimits_WhenRegistering_ThenTooManyRequestsWithTheMessageIsReturned()
    {
        var gateway = new StubGateway { RegisterResult = new(HeimdallAuthOutcome.RateLimited) };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/auth/register", new
        {
            name = "New Person",
            email = "new@example.test",
            password = "a-long-secret"
        });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Contains(HeimdallAuthMessages.TooManyAttempts, body, StringComparison.Ordinal);
    }

    [FunctionalFact]
    public async Task GivenHeimdallRateLimits_WhenLoggingIn_ThenTooManyRequestsWithTheMessageIsReturned()
    {
        var gateway = new StubGateway { LoginResult = new(HeimdallAuthOutcome.RateLimited) };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/auth/login", new
        {
            email = "user@example.test",
            password = "secret-in-transit"
        });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Contains(HeimdallAuthMessages.TooManyAttempts, body, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-in-transit", body, StringComparison.Ordinal);
    }

    [FunctionalFact]
    public async Task GivenHeimdallRateLimits_WhenVerifyingEmail_ThenTooManyRequestsWithTheMessageIsReturned()
    {
        var gateway = new StubGateway { EmptyResult = new(HeimdallAuthOutcome.RateLimited) };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/auth/verify-email", new
        {
            token = "verification-token"
        });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Contains(HeimdallAuthMessages.TooManyAttempts, body, StringComparison.Ordinal);
    }

    [FunctionalFact]
    public async Task GivenHeimdallRateLimitsWithAWait_WhenLoggingIn_ThenItsMessageAndRetryAfterAreReturned()
    {
        // Given
        var gateway = new StubGateway
        {
            LoginResult = new(HeimdallAuthOutcome.RateLimited)
            {
                Message = "Too many requests.",
                RetryAfterSeconds = 37
            }
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        // When
        var response = await client.PostAsJsonAsync("/api/auth/login", new
        {
            email = "user@example.test",
            password = "secret-in-transit"
        });
        var body = await response.Content.ReadAsStringAsync();
        var envelope = await response.Content.ReadFromJsonAsync<LoginEnvelope>();

        // Then — Heimdall's answer, as Heimdall gave it, and nothing of the relay's own state.
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(37), response.Headers.RetryAfter?.Delta);
        Assert.Equal(["Too many requests."], envelope?.Errors);
        Assert.DoesNotContain("secret-in-transit", body, StringComparison.Ordinal);
        Assert.DoesNotContain("outcome", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("retryAfter", body, StringComparison.OrdinalIgnoreCase);
    }

    [FunctionalFact]
    public async Task GivenHeimdallRateLimitsWithoutAWait_WhenResendingVerification_ThenNoRetryAfterIsReturned()
    {
        // Given — Heimdall's account-email budget names its own refusal.
        const string message = "An email of this kind was sent to you recently. Try again in a few minutes.";
        var gateway = new StubGateway
        {
            EmptyResult = new(HeimdallAuthOutcome.RateLimited) { Message = message }
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", Token());

        // When
        var response = await client.PostAsync("/api/auth/resend-verification", null);
        var body = await response.Content.ReadAsStringAsync();

        // Then
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.False(response.Headers.Contains("Retry-After"));
        Assert.Contains(message, body, StringComparison.Ordinal);
    }

    [FunctionalFact]
    public async Task GivenHeimdallRateLimitsAChallengeResend_WhenResendingTheCode_ThenTheRefusalIsRelayed()
    {
        // Given — counted by the caller's address, so relaying it says nothing about any account.
        var gateway = new StubGateway
        {
            ResendResult = new(HeimdallAuthOutcome.RateLimited)
            {
                Message = "Too many requests.",
                RetryAfterSeconds = 12
            }
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        // When
        var response = await client.PostAsJsonAsync("/api/auth/2fa/challenge/resend", new
        {
            challengeToken = "challenge"
        });
        var body = await response.Content.ReadAsStringAsync();

        // Then
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(12), response.Headers.RetryAfter?.Delta);
        Assert.Contains("Too many requests.", body, StringComparison.Ordinal);
    }

    [FunctionalFact]
    public async Task GivenHeimdallAnswersConflict_WhenEnablingTwoFactor_ThenConflictWithItsMessageIsReturned()
    {
        // Given
        var gateway = new StubGateway
        {
            SetupResult = new(HeimdallAuthOutcome.Conflict)
            {
                Message = "Two-factor authentication is already active."
            }
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", Token());

        // When
        var response = await client.PostAsJsonAsync("/api/auth/2fa/enable", new
        {
            methods = new[] { "App" }
        });
        var body = await response.Content.ReadAsStringAsync();

        // Then
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.False(response.Headers.Contains("Retry-After"));
        Assert.Contains("Two-factor authentication is already active.", body, StringComparison.Ordinal);
    }

    [FunctionalFact]
    public async Task GivenHeimdallAnswersConflictWithoutAMessage_WhenSigningInWithGoogle_ThenFortunasMessageIsReturned()
    {
        // Given
        var gateway = new StubGateway { GoogleResult = new(HeimdallAuthOutcome.Conflict) };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        // When
        var response = await client.PostAsJsonAsync("/api/auth/google", new { idToken = "id-token" });
        var body = await response.Content.ReadAsStringAsync();

        // Then
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains(HeimdallAuthMessages.IdentityConflict, body, StringComparison.Ordinal);
    }

    [FunctionalFact]
    public async Task GivenAClosedScope_WhenRegistering_ThenTheUnavailableMessageIsReturned()
    {
        var gateway = new StubGateway { RegisterResult = new(HeimdallAuthOutcome.Closed) };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/auth/register", new
        {
            name = "New Person",
            email = "new@example.test",
            password = "a-long-secret"
        });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Contains(HeimdallAuthMessages.RegistrationUnavailable, body, StringComparison.Ordinal);
    }

    [FunctionalFact]
    public async Task GivenAShortPassword_WhenRegistering_ThenBadRequestAndHeimdallIsNotCalled()
    {
        var gateway = new StubGateway();
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/auth/register", new
        {
            name = "New Person",
            email = "new@example.test",
            password = "1234567"
        });

        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Password must be at least 8 characters.", body, StringComparison.Ordinal);
        Assert.Equal(0, gateway.RegisterCalls);
    }

    [FunctionalFact]
    public async Task GivenElevenRegistrationsInAMinute_WhenRegistering_ThenTheLastIsRateLimited()
    {
        var gateway = new StubGateway
        {
            RegisterResult = new(HeimdallAuthOutcome.Succeeded, new HeimdallRegistrationResult(false))
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();
        HttpResponseMessage? response = null;

        for (var attempt = 0; attempt < 11; attempt++)
        {
            response?.Dispose();
            response = await client.PostAsJsonAsync("/api/auth/register", new
            {
                name = "New Person",
                email = "new@example.test",
                password = "a-long-secret"
            });
        }

        using (response)
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, response!.StatusCode);
        }
    }

    [FunctionalFact]
    public async Task GivenACodeThatCreatesTheAccount_WhenRegistering_ThenCreatedSaysSignInAndNamesNoPerson()
    {
        var gateway = new StubGateway
        {
            RegisterResult = new(HeimdallAuthOutcome.Succeeded, new HeimdallRegistrationResult(true))
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/auth/register", new
        {
            name = "New Person",
            email = "new@example.test",
            password = "never-return-this",
            invitationCode = "  CODE-NEVER-ECHOED "
        });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Contains("Your account is ready. You can sign in now.", body, StringComparison.Ordinal);
        Assert.DoesNotContain(HeimdallAuthMessages.RegistrationRequested, body, StringComparison.Ordinal);
        Assert.DoesNotContain("personId", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("CODE-NEVER-ECHOED", body, StringComparison.Ordinal);
        Assert.DoesNotContain("never-return-this", body, StringComparison.Ordinal);
        Assert.Equal("CODE-NEVER-ECHOED", gateway.RegisterInvitationCode);
    }

    [FunctionalFact]
    public async Task GivenNoCode_WhenRegistering_ThenAcceptedAsBeforeAndNoCodeIsSent()
    {
        var gateway = new StubGateway
        {
            RegisterResult = new(HeimdallAuthOutcome.Succeeded, new HeimdallRegistrationResult(false))
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/auth/register", new
        {
            name = "New Person",
            email = "new@example.test",
            password = "a-long-secret",
            invitationCode = "   "
        });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Contains(HeimdallAuthMessages.RegistrationRequested, body, StringComparison.Ordinal);
        Assert.Equal(1, gateway.RegisterCalls);
        Assert.Null(gateway.RegisterInvitationCode);
    }

    [FunctionalFact]
    public async Task GivenAnInviteOnlyScope_WhenRegisteringWithoutACode_ThenForbiddenAsksForOne()
    {
        var gateway = new StubGateway { RegisterResult = new(HeimdallAuthOutcome.InvitationRequired) };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/auth/register", new
        {
            name = "New Person",
            email = "new@example.test",
            password = "a-long-secret"
        });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("This scope accepts registrations by invitation only.", body, StringComparison.Ordinal);
        Assert.DoesNotContain(HeimdallAuthMessages.RegistrationUnavailable, body, StringComparison.Ordinal);
    }

    [FunctionalFact]
    public async Task GivenAClosedScope_WhenRegisteringWithACode_ThenForbiddenWithTheUnavailableMessage()
    {
        var gateway = new StubGateway { RegisterResult = new(HeimdallAuthOutcome.Closed) };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/auth/register", new
        {
            name = "New Person",
            email = "new@example.test",
            password = "a-long-secret",
            invitationCode = "ABCD-EFGH-JKMN"
        });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains(HeimdallAuthMessages.RegistrationUnavailable, body, StringComparison.Ordinal);
    }

    [FunctionalTheory]
    [InlineData("This invitation code is not valid.", "This invitation code is not valid.")]
    [InlineData(null, "This invitation code is not valid.")]
    public async Task GivenACodeHeimdallRefuses_WhenRegistering_ThenBadRequestWithHeimdallsMessage(
        string? heimdallMessage, string expected)
    {
        var gateway = new StubGateway
        {
            RegisterResult = new(HeimdallAuthOutcome.InvalidRequest) { Message = heimdallMessage }
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/auth/register", new
        {
            name = "New Person",
            email = "new@example.test",
            password = "a-long-secret",
            invitationCode = "CODE-NEVER-ECHOED"
        });
        var envelope = await response.Content.ReadFromJsonAsync<ErrorsEnvelope>();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal([expected], envelope?.Errors);
    }

    [FunctionalFact]
    public async Task GivenACodeForAnAddressAlreadyHeld_WhenRegistering_ThenConflictWithHeimdallsMessage()
    {
        const string held = "This address already has an account. Sign in instead.";
        var gateway = new StubGateway
        {
            RegisterResult = new(HeimdallAuthOutcome.Conflict) { Message = held }
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/auth/register", new
        {
            name = "New Person",
            email = "new@example.test",
            password = "a-long-secret",
            invitationCode = "ABCD-EFGH-JKMN"
        });
        var envelope = await response.Content.ReadFromJsonAsync<ErrorsEnvelope>();

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal([held], envelope?.Errors);
    }

    [FunctionalFact]
    public async Task GivenACodeOver64Characters_WhenRegistering_ThenBadRequestAndHeimdallIsNotCalled()
    {
        var gateway = new StubGateway();
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();
        var code = new string('C', 65);

        var response = await client.PostAsJsonAsync("/api/auth/register", new
        {
            name = "New Person",
            email = "new@example.test",
            password = "a-long-secret",
            invitationCode = code
        });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(HeimdallAuthMessages.InvitationCodeTooLong, body, StringComparison.Ordinal);
        Assert.DoesNotContain(code, body, StringComparison.Ordinal);
        Assert.Equal(0, gateway.RegisterCalls);
    }

    [FunctionalFact]
    public async Task GivenACode_WhenSigningInWithGoogle_ThenItIsPassedAndTheSignInIsAnsweredAsAnyOther()
    {
        var gateway = new StubGateway
        {
            GoogleResult = new(HeimdallAuthOutcome.Succeeded, new("google-token", ExpiresAt, true))
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/auth/google", new
        {
            idToken = "google-id-token",
            invitationCode = " CODE-NEVER-ECHOED "
        });
        var body = await response.Content.ReadAsStringAsync();
        var envelope = await response.Content.ReadFromJsonAsync<GoogleEnvelope>();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("google-token", envelope?.Data?.Token);
        Assert.Equal("CODE-NEVER-ECHOED", gateway.GoogleInvitationCode);
        Assert.DoesNotContain("CODE-NEVER-ECHOED", body, StringComparison.Ordinal);
    }

    [FunctionalFact]
    public async Task GivenAnInviteOnlyScope_WhenSigningUpWithGoogleWithoutACode_ThenForbiddenAsksForOne()
    {
        var gateway = new StubGateway { GoogleResult = new(HeimdallAuthOutcome.InvitationRequired) };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/auth/google", new { idToken = "google-id-token" });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("This scope accepts registrations by invitation only.", body, StringComparison.Ordinal);
    }

    [FunctionalFact]
    public async Task GivenACodeHeimdallRefuses_WhenSigningInWithGoogle_ThenBadRequestWithHeimdallsMessage()
    {
        var gateway = new StubGateway
        {
            GoogleResult = new(HeimdallAuthOutcome.InvalidRequest) { Message = "This invitation code is not valid." }
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/auth/google", new
        {
            idToken = "google-id-token",
            invitationCode = "CODE-NEVER-ECHOED"
        });
        var envelope = await response.Content.ReadFromJsonAsync<ErrorsEnvelope>();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(["This invitation code is not valid."], envelope?.Errors);
    }

    [FunctionalFact]
    public async Task GivenACodeOver64Characters_WhenSigningInWithGoogle_ThenBadRequestAndHeimdallIsNotCalled()
    {
        var gateway = new StubGateway();
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();
        var code = new string('C', 65);

        var response = await client.PostAsJsonAsync("/api/auth/google", new
        {
            idToken = "google-id-token",
            invitationCode = code
        });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(HeimdallAuthMessages.InvitationCodeTooLong, body, StringComparison.Ordinal);
        Assert.DoesNotContain(code, body, StringComparison.Ordinal);
        Assert.Equal(0, gateway.GoogleCalls);
    }

    [FunctionalFact]
    public async Task GivenACodeAndNoBearerToken_WhenChecking_ThenValidityAndExpiryAreReturnedForTheConfiguredScope()
    {
        var gateway = new StubGateway
        {
            CheckResult = new(HeimdallAuthOutcome.Succeeded,
                new HeimdallInvitationCheckResult(true, new DateTime(2026, 12, 9, 10, 30, 0, DateTimeKind.Utc)))
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/auth/invitations/check", new
        {
            code = " CODE-NEVER-ECHOED "
        });
        var body = await response.Content.ReadAsStringAsync();
        var envelope = await response.Content.ReadFromJsonAsync<CheckEnvelope>();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(envelope?.Data?.Valid);
        Assert.Equal(DateTimeOffset.Parse("2026-12-09T10:30:00Z"), envelope?.Data?.ExpiresAt);
        // The gateway sends it trimmed (HeimdallRelayEndToEndTests pins Heimdall's exact body).
        Assert.Equal((" CODE-NEVER-ECHOED ", ConfiguredScope), gateway.CheckRequest);
        Assert.DoesNotContain("CODE-NEVER-ECHOED", body, StringComparison.Ordinal);
    }

    [FunctionalFact]
    public async Task GivenACodeHeimdallWouldNotAccept_WhenChecking_ThenNotValidWithNoExpiryIsReturned()
    {
        var gateway = new StubGateway
        {
            CheckResult = new(HeimdallAuthOutcome.Succeeded, new HeimdallInvitationCheckResult(false, null))
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/auth/invitations/check", new { code = "ABCD-EFGH-JKMN" });
        var envelope = await response.Content.ReadFromJsonAsync<CheckEnvelope>();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(envelope?.Data?.Valid);
        Assert.Null(envelope?.Data?.ExpiresAt);
    }

    [FunctionalFact]
    public async Task GivenACallerSuppliedScope_WhenChecking_ThenFortunasConfiguredScopeIsSentInstead()
    {
        var gateway = new StubGateway
        {
            CheckResult = new(HeimdallAuthOutcome.Succeeded, new HeimdallInvitationCheckResult(false, null))
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync(
            $"/api/auth/invitations/check?scopeId={OtherScope}",
            new { code = "ABCD-EFGH-JKMN", scopeId = OtherScope });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(("ABCD-EFGH-JKMN", ConfiguredScope), gateway.CheckRequest);
    }

    [FunctionalTheory]
    [InlineData("{}")]
    [InlineData("{\"code\":null}")]
    [InlineData("{\"code\":\"\"}")]
    [InlineData("{\"code\":\"   \"}")]
    public async Task GivenNoCode_WhenChecking_ThenBadRequestAndHeimdallIsNotCalled(string json)
    {
        var gateway = new StubGateway();
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.PostAsync("/api/auth/invitations/check",
            new StringContent(json, System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, gateway.CheckCalls);
    }

    [FunctionalFact]
    public async Task GivenABlankCode_WhenChecking_ThenTheCodeIsRequired()
    {
        var gateway = new StubGateway();
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/auth/invitations/check", new { code = "  " });
        var envelope = await response.Content.ReadFromJsonAsync<ErrorsEnvelope>();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal([HeimdallAuthMessages.InvitationCodeRequired], envelope?.Errors);
    }

    [FunctionalFact]
    public async Task GivenACodeOver64Characters_WhenChecking_ThenBadRequestAndHeimdallIsNotCalled()
    {
        var gateway = new StubGateway();
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();
        var code = new string('C', 65);

        var response = await client.PostAsJsonAsync("/api/auth/invitations/check", new { code });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(HeimdallAuthMessages.InvitationCodeTooLong, body, StringComparison.Ordinal);
        Assert.DoesNotContain(code, body, StringComparison.Ordinal);
        Assert.Equal(0, gateway.CheckCalls);
    }

    [FunctionalFact]
    public async Task GivenHeimdallRateLimitsWithAWait_WhenChecking_ThenItsMessageAndRetryAfterAreReturned()
    {
        var gateway = new StubGateway
        {
            CheckResult = new(HeimdallAuthOutcome.RateLimited)
            {
                Message = "Too many requests.",
                RetryAfterSeconds = 23
            }
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/auth/invitations/check", new { code = "ABCD-EFGH-JKMN" });
        var envelope = await response.Content.ReadFromJsonAsync<ErrorsEnvelope>();

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(23), response.Headers.RetryAfter?.Delta);
        Assert.Equal(["Too many requests."], envelope?.Errors);
    }

    [FunctionalTheory]
    [InlineData(HeimdallAuthOutcome.Unavailable)]
    [InlineData(HeimdallAuthOutcome.InvalidRequest)]
    [InlineData(HeimdallAuthOutcome.Rejected)]
    [InlineData(HeimdallAuthOutcome.NotFound)]
    [InlineData(HeimdallAuthOutcome.Conflict)]
    public async Task GivenHeimdallRefusesOrIsUnreachable_WhenChecking_ThenServiceUnavailableWithoutTheCode(
        HeimdallAuthOutcome outcome)
    {
        var gateway = new StubGateway { CheckResult = new(outcome) { Message = "Heimdall's own refusal." } };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/auth/invitations/check", new
        {
            code = "CODE-NEVER-ECHOED"
        });
        var body = await response.Content.ReadAsStringAsync();
        var envelope = JsonSerializer.Deserialize<ErrorsEnvelope>(body, JsonSerializerOptions.Web);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal([HeimdallAuthMessages.ServiceUnavailable], envelope?.Errors);
        Assert.DoesNotContain("CODE-NEVER-ECHOED", body, StringComparison.Ordinal);
    }

    [FunctionalFact]
    public async Task GivenElevenChecksInAMinute_WhenChecking_ThenTheLastIsRateLimited()
    {
        var gateway = new StubGateway
        {
            CheckResult = new(HeimdallAuthOutcome.Succeeded, new HeimdallInvitationCheckResult(false, null))
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();
        HttpResponseMessage? response = null;

        for (var attempt = 0; attempt < 11; attempt++)
        {
            response?.Dispose();
            response = await client.PostAsJsonAsync("/api/auth/invitations/check", new { code = "ABCD-EFGH-JKMN" });
        }

        using (response)
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, response!.StatusCode);
            Assert.Equal(10, gateway.CheckCalls);
        }
    }

    [FunctionalTheory]
    [InlineData("Closed")]
    [InlineData("InviteOnly")]
    [InlineData("OpenWithInvites")]
    [InlineData("OpenWithoutInvites")]
    public async Task GivenAModeAndNoBearerToken_WhenLookingItUp_ThenTheConfiguredScopesModeIsReturned(string mode)
    {
        var gateway = new StubGateway
        {
            ModeResult = new(HeimdallAuthOutcome.Succeeded,
                new HeimdallRegistrationModeResult(Enum.Parse<RegistrationMode>(mode)))
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/auth/registration-mode");
        var envelope = await response.Content.ReadFromJsonAsync<ModeEnvelope>();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(mode, envelope?.Data?.Mode);
        Assert.Equal(ConfiguredScope, gateway.ModeScopeId);
    }

    [FunctionalFact]
    public async Task GivenACallerSuppliedScope_WhenLookingUpTheMode_ThenFortunasConfiguredScopeIsAskedInstead()
    {
        var gateway = new StubGateway
        {
            ModeResult = new(HeimdallAuthOutcome.Succeeded,
                new HeimdallRegistrationModeResult(RegistrationMode.InviteOnly))
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.GetAsync($"/api/auth/registration-mode?scopeId={OtherScope}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(ConfiguredScope, gateway.ModeScopeId);
    }

    [FunctionalFact]
    public async Task GivenHeimdallRateLimitsWithAWait_WhenLookingUpTheMode_ThenItsMessageAndRetryAfterAreReturned()
    {
        var gateway = new StubGateway
        {
            ModeResult = new(HeimdallAuthOutcome.RateLimited)
            {
                Message = "Too many requests.",
                RetryAfterSeconds = 19
            }
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/auth/registration-mode");
        var envelope = await response.Content.ReadFromJsonAsync<ErrorsEnvelope>();

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(19), response.Headers.RetryAfter?.Delta);
        Assert.Equal(["Too many requests."], envelope?.Errors);
    }

    [FunctionalTheory]
    [InlineData(HeimdallAuthOutcome.Unavailable)]
    [InlineData(HeimdallAuthOutcome.InvalidRequest)]
    [InlineData(HeimdallAuthOutcome.Rejected)]
    [InlineData(HeimdallAuthOutcome.NotFound)]
    [InlineData(HeimdallAuthOutcome.Conflict)]
    public async Task GivenHeimdallNamesNoMode_WhenLookingItUp_ThenServiceUnavailableIsReturned(
        HeimdallAuthOutcome outcome)
    {
        var gateway = new StubGateway { ModeResult = new(outcome) { Message = "Heimdall's own refusal." } };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/auth/registration-mode");
        var envelope = await response.Content.ReadFromJsonAsync<ErrorsEnvelope>();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal([HeimdallAuthMessages.ServiceUnavailable], envelope?.Errors);
    }

    [FunctionalFact]
    public async Task GivenElevenLookupsInAMinute_WhenLookingUpTheMode_ThenTheLastIsRateLimited()
    {
        var gateway = new StubGateway
        {
            ModeResult = new(HeimdallAuthOutcome.Succeeded,
                new HeimdallRegistrationModeResult(RegistrationMode.InviteOnly))
        };
        await using var factory = CreateFactory(gateway);
        using var client = factory.CreateClient();
        HttpResponseMessage? response = null;

        for (var attempt = 0; attempt < 11; attempt++)
        {
            response?.Dispose();
            response = await client.GetAsync("/api/auth/registration-mode");
        }

        using (response)
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, response!.StatusCode);
            Assert.Equal(10, gateway.ModeCalls);
        }
    }

    private static WebApplicationFactory<Program> CreateFactory(StubGateway gateway)
    {
        foreach (var setting in ValidSettings())
        {
            Environment.SetEnvironmentVariable(setting.Key, setting.Value);
        }

        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(Environments.Development);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.RemoveAll<IHeimdallAuthGateway>();
                services.RemoveAll<IUserProfileProvisioner>();
                services.AddSingleton<IHeimdallAuthGateway>(gateway);
                services.AddSingleton<IUserProfileProvisioner, StubUserProfileProvisioner>();
            });
        });
    }

    private static string Token()
    {
        var identity = new FortunaIdentity(Guid.NewGuid(), (int)HeimdallRoles.User, TestHeimdallKeySet.ScopeId, [])
        {
            DisplayName = "Test User"
        };

        return TestHeimdallKeySet.Sign(new JwtConfiguration(
            3600, Issuer, Audience, string.Empty, new FortunaIdentityMapper().ToClaims(identity)));
    }

    private static Dictionary<string, string?> ValidSettings() => new()
    {
        ["FORTUNA_DATA_CONNECTIONSTRING"] = TestDatabase.Unreachable,
        ["FORTUNA_DATA_DATABASETYPE"] = "PostgreSql",
        ["FORTUNA_STORAGE_PROVIDER"] = "Filesystem",
        ["FORTUNA_STORAGE_PATH"] = Path.Combine(Path.GetTempPath(), "fortuna-api-tests"),
        ["FORTUNA_LOG_DIRECTORY"] = Path.Combine(Path.GetTempPath(), "fortuna-api-test-logs"),
        ["FORTUNA_AUTH_TOKEN_ISSUER"] = Issuer,
        ["FORTUNA_AUTH_TOKEN_AUDIENCE"] = Audience,
        ["FORTUNA_AUTH_TOKEN_EXPIRATION_IN_SECONDS"] = "3600",
        ["FORTUNA_DEFAULT_DISPLAY_CURRENCY"] = "BRL",
        ["FORTUNA_LOCALE"] = "pt-BR",
        ["FORTUNA_LOCAL_AUTH_ENABLED"] = "false",
        ["FORTUNA_HEIMDALL_BASE_URL"] = "https://heimdall.example.test",
        ["FORTUNA_HEIMDALL_JWKS_URL"] = TestHeimdallKeySet.Url,
        ["FORTUNA_LOCAL_TOKEN_SECRET"] = "fortuna-tests-local-token-secret-with-enough-entropy",
        ["FORTUNA_HEIMDALL_SCOPE_ID"] = TestHeimdallKeySet.ScopeIdText
    };

    private static string WithoutTimestamp(string body) =>
        Regex.Replace(body, "\"timestamp\":\"[^\"]*\"", "\"timestamp\":\"\"");

    private sealed class StubGateway : IHeimdallAuthGateway
    {
        public HeimdallAuthResult<HeimdallLoginResult> LoginResult { get; init; } =
            new(HeimdallAuthOutcome.Rejected);
        public HeimdallAuthResult<HeimdallGoogleSignInResult> GoogleResult { get; init; } =
            new(HeimdallAuthOutcome.Rejected);
        public HeimdallAuthResult<HeimdallTwoFactorVerificationResult> TwoFactorResult { get; init; } =
            new(HeimdallAuthOutcome.Rejected);
        public HeimdallAuthResult<object> SignOutResult { get; init; } =
            new(HeimdallAuthOutcome.Rejected);
        public HeimdallAuthResult<object> EmptyResult { get; init; } =
            new(HeimdallAuthOutcome.Rejected);
        public HeimdallAuthResult<HeimdallTwoFactorStatusResult> StatusResult { get; init; } =
            new(HeimdallAuthOutcome.Rejected);
        public HeimdallAuthResult<HeimdallTwoFactorSetupResult> SetupResult { get; init; } =
            new(HeimdallAuthOutcome.Rejected);
        public HeimdallAuthResult<HeimdallRecoveryCodesResult> RecoveryCodesResult { get; init; } =
            new(HeimdallAuthOutcome.Rejected);
        public HeimdallAuthResult<HeimdallTwoFactorDisabledResult> DisabledResult { get; init; } =
            new(HeimdallAuthOutcome.Rejected);
        public int LoginCalls { get; private set; }
        public string? SignOutToken { get; private set; }
        public string? AuthenticatedToken { get; private set; }
        public (string Email, Guid ScopeId)? RecoveryRequest { get; private set; }
        public int RecoveryCalls { get; private set; }
        public HeimdallAuthResult<HeimdallRegistrationResult> RegisterResult { get; init; } =
            new(HeimdallAuthOutcome.Rejected);
        public (string Name, string Email, Guid ScopeId)? RegisterRequest { get; private set; }
        public int RegisterCalls { get; private set; }
        public string? RegisterInvitationCode { get; private set; }
        public int GoogleCalls { get; private set; }
        public string? GoogleInvitationCode { get; private set; }
        public (string Token, string? Password)? VerifyEmailRequest { get; private set; }
        public HeimdallAuthResult<object> ResendResult { get; init; } =
            new(HeimdallAuthOutcome.Rejected);
        public string? ResendChallengeToken { get; private set; }
        public HeimdallAuthResult<HeimdallInvitationCheckResult> CheckResult { get; init; } =
            new(HeimdallAuthOutcome.Rejected);
        public (string Code, Guid ScopeId)? CheckRequest { get; private set; }
        public int CheckCalls { get; private set; }
        public HeimdallAuthResult<HeimdallRegistrationModeResult> ModeResult { get; init; } =
            new(HeimdallAuthOutcome.Rejected);
        public Guid? ModeScopeId { get; private set; }
        public int ModeCalls { get; private set; }

        public Task<HeimdallAuthResult<HeimdallRegistrationResult>> RegisterAsync(
            string name, string email, string password, Guid scopeId, string? invitationCode,
            CancellationToken cancellationToken)
        {
            RegisterCalls++;
            RegisterRequest = (name, email, scopeId);
            RegisterInvitationCode = invitationCode;

            return Task.FromResult(RegisterResult);
        }

        public Task<HeimdallAuthResult<object>> ResendTwoFactorChallengeCodeAsync(
            string challengeToken, CancellationToken cancellationToken)
        {
            ResendChallengeToken = challengeToken;

            return Task.FromResult(ResendResult);
        }

        public Task<HeimdallAuthResult<HeimdallLoginResult>> LoginAsync(
            string email, string password, Guid scopeId, CancellationToken cancellationToken)
        {
            LoginCalls++;

            return Task.FromResult(LoginResult);
        }

        public Task<HeimdallAuthResult<HeimdallGoogleSignInResult>> GoogleSignInAsync(
            string idToken, Guid scopeId, string? invitationCode, CancellationToken cancellationToken)
        {
            GoogleCalls++;
            GoogleInvitationCode = invitationCode;

            return Task.FromResult(GoogleResult);
        }

        public Task<HeimdallAuthResult<HeimdallTwoFactorVerificationResult>> VerifyTwoFactorAsync(
            string challengeToken, string? code, string? recoveryCode,
            CancellationToken cancellationToken) => Task.FromResult(TwoFactorResult);

        public Task<HeimdallAuthResult<object>> GoogleSignOutAsync(
            string bearerToken, CancellationToken cancellationToken)
        {
            SignOutToken = bearerToken;

            return Task.FromResult(SignOutResult);
        }

        public Task<HeimdallAuthResult<object>> RequestPasswordRecoveryAsync(
            string email, Guid scopeId, CancellationToken cancellationToken)
        {
            RecoveryCalls++;
            RecoveryRequest = (email, scopeId);

            return Task.FromResult(EmptyResult);
        }

        public Task<HeimdallAuthResult<object>> ResetPasswordAsync(
            string token, string newPassword, CancellationToken cancellationToken) =>
            Task.FromResult(EmptyResult);

        public Task<HeimdallAuthResult<object>> VerifyEmailAsync(
            string token, string? password, CancellationToken cancellationToken)
        {
            VerifyEmailRequest = (token, password);

            return Task.FromResult(EmptyResult);
        }

        public Task<HeimdallAuthResult<object>> ResendVerificationAsync(
            string bearerToken, CancellationToken cancellationToken)
        {
            AuthenticatedToken = bearerToken;

            return Task.FromResult(EmptyResult);
        }

        public Task<HeimdallAuthResult<HeimdallTwoFactorStatusResult>> GetTwoFactorStatusAsync(
            string bearerToken, CancellationToken cancellationToken)
        {
            AuthenticatedToken = bearerToken;

            return Task.FromResult(StatusResult);
        }

        public Task<HeimdallAuthResult<HeimdallTwoFactorSetupResult>> EnableTwoFactorAsync(
            IReadOnlyCollection<string> methods, string bearerToken,
            CancellationToken cancellationToken)
        {
            AuthenticatedToken = bearerToken;

            return Task.FromResult(SetupResult);
        }

        public Task<HeimdallAuthResult<HeimdallRecoveryCodesResult>> ConfirmTwoFactorAsync(
            string? appCode, string? emailCode, string bearerToken,
            CancellationToken cancellationToken)
        {
            AuthenticatedToken = bearerToken;

            return Task.FromResult(RecoveryCodesResult);
        }

        public Task<HeimdallAuthResult<HeimdallTwoFactorDisabledResult>> DisableTwoFactorAsync(
            string password, string? code, string? recoveryCode, string bearerToken,
            CancellationToken cancellationToken)
        {
            AuthenticatedToken = bearerToken;

            return Task.FromResult(DisabledResult);
        }

        public Task<HeimdallAuthResult<HeimdallRecoveryCodesResult>> RegenerateRecoveryCodesAsync(
            string? code, string? recoveryCode, string bearerToken,
            CancellationToken cancellationToken)
        {
            AuthenticatedToken = bearerToken;

            return Task.FromResult(RecoveryCodesResult);
        }

        public Task<HeimdallAuthResult<HeimdallInvitationCheckResult>> CheckInvitationCodeAsync(
            string code, Guid scopeId, CancellationToken cancellationToken)
        {
            CheckCalls++;
            CheckRequest = (code, scopeId);

            return Task.FromResult(CheckResult);
        }

        public Task<HeimdallAuthResult<HeimdallRegistrationModeResult>> GetRegistrationModeAsync(
            Guid scopeId, CancellationToken cancellationToken)
        {
            ModeCalls++;
            ModeScopeId = scopeId;

            return Task.FromResult(ModeResult);
        }
    }

    private sealed class StubUserProfileProvisioner : IUserProfileProvisioner
    {
        public Task<UserProfileSnapshot> GetOrCreateAsync(
            Guid externalSubject,
            string displayName,
            CancellationToken cancellationToken)
        {
            var now = DateTimeOffset.UtcNow;

            return Task.FromResult(new UserProfileSnapshot(
                Guid.NewGuid(), externalSubject, displayName, "BRL", false, now, now));
        }
    

        public Task RecordEmailAsync(Guid subject, string email, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<bool> HasEmailAsync(Guid subject, CancellationToken cancellationToken) => Task.FromResult(false);
    }

    private sealed record LoginEnvelope(LoginData? Data, IReadOnlyCollection<string> Errors);
    private sealed record LoginData(
        string? Token,
        DateTimeOffset? ExpiresAt,
        bool? EmailVerified,
        bool RequiresTwoFactor,
        string? ChallengeToken,
        IReadOnlyCollection<string>? AvailableMethods);
    private sealed record ErrorsEnvelope(IReadOnlyCollection<string> Errors);
    private sealed record CheckEnvelope(CheckData? Data);
    private sealed record CheckData(bool Valid, DateTimeOffset? ExpiresAt);
    private sealed record ModeEnvelope(ModeData? Data);
    private sealed record ModeData(string Mode);
    private sealed record GoogleEnvelope(GoogleData? Data);
    private sealed record GoogleData(string Token, DateTimeOffset ExpiresAt, bool EmailVerified);
    private sealed record TwoFactorEnvelope(TwoFactorData? Data);
    private sealed record TwoFactorData(string Token, DateTimeOffset ExpiresAt, bool EmailVerified);
}
