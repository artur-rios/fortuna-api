using System.Reflection;
using ArturRios.Fortuna.Command.Handlers;
using ArturRios.Fortuna.Command.Input;
using ArturRios.Fortuna.Command.Input.Validation;
using ArturRios.Fortuna.Command.Output;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Security;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Fortuna.Command.Tests;

public sealed class HeimdallAuthCommandHandlerTests
{
    private static readonly Guid ScopeId = Guid.Parse("00000000-0000-0000-0000-000000000076");
    private static readonly DateTimeOffset ExpiresAt = DateTimeOffset.Parse("2026-09-09T13:00:00Z");

    [UnitFact]
    public async Task GivenValidCredentials_WhenLoggingIn_ThenConfiguredScopeAndTokenAreReturned()
    {
        var gateway = new StubGateway
        {
            LoginResult = new(HeimdallAuthOutcome.Succeeded,
                new("token", ExpiresAt, true, false, null, null))
        };
        var handler = new LoginThroughApiCommandHandler(
            gateway, new(ScopeId)).Validated(new LoginThroughApiCommandValidator());

        var result = await handler.HandleAsync(new()
        {
            Email = " user@example.test ",
            Password = "do-not-log-this"
        });

        Assert.Equal("token", result.Data?.Token);
        Assert.Equal(ExpiresAt, result.Data?.ExpiresAt);
        Assert.Equal(("user@example.test", "do-not-log-this", ScopeId), gateway.LoginRequest);
        Assert.Contains(HeimdallAuthMessages.AuthenticatedSuccessfully, result.Messages);
    }

    [UnitFact]
    public async Task GivenTwoFactorAccount_WhenLoggingIn_ThenChallengeIsReturnedWithoutToken()
    {
        var gateway = new StubGateway
        {
            LoginResult = new(HeimdallAuthOutcome.Succeeded,
                new(null, null, null, true, "challenge", ["App", "Email"]))
        };
        var handler = new LoginThroughApiCommandHandler(
            gateway, new(ScopeId)).Validated(new LoginThroughApiCommandValidator());

        var result = await handler.HandleAsync(new()
        {
            Email = "user@example.test",
            Password = "secret"
        });

        Assert.True(result.Data?.RequiresTwoFactor);
        Assert.Equal("challenge", result.Data?.ChallengeToken);
        Assert.Null(result.Data?.Token);
        Assert.Equal(["App", "Email"], result.Data?.AvailableMethods);
    }

    [UnitTheory]
    [InlineData(HeimdallAuthOutcome.Rejected, HeimdallAuthMessages.AuthenticationRejected)]
    [InlineData(HeimdallAuthOutcome.InvalidRequest, HeimdallAuthMessages.AuthenticationRejected)]
    [InlineData(HeimdallAuthOutcome.Unavailable, HeimdallAuthMessages.ServiceUnavailable)]
    [InlineData(HeimdallAuthOutcome.RateLimited, HeimdallAuthMessages.TooManyAttempts)]
    public async Task GivenUpstreamFailure_WhenLoggingIn_ThenSafeFailureIsReturned(
        HeimdallAuthOutcome outcome,
        string expected)
    {
        var gateway = new StubGateway { LoginResult = new(outcome) };
        var handler = new LoginThroughApiCommandHandler(
            gateway, new(ScopeId)).Validated(new LoginThroughApiCommandValidator());

        var result = await handler.HandleAsync(new()
        {
            Email = "user@example.test",
            Password = "secret"
        });

        Assert.Contains(expected, result.Errors);
        Assert.DoesNotContain("secret", string.Join(' ', result.Errors), StringComparison.Ordinal);
    }

    [UnitTheory]
    [InlineData("", "secret", HeimdallAuthMessages.EmailRequired)]
    [InlineData("invalid", "secret", HeimdallAuthMessages.EmailInvalid)]
    [InlineData("user@example.test", "", HeimdallAuthMessages.PasswordRequired)]
    public async Task GivenMalformedLogin_WhenLoggingIn_ThenValidationFailsWithoutCallingHeimdall(
        string email,
        string password,
        string expected)
    {
        var gateway = new StubGateway();
        var handler = new LoginThroughApiCommandHandler(
            gateway, new(ScopeId)).Validated(new LoginThroughApiCommandValidator());

        var result = await handler.HandleAsync(new() { Email = email, Password = password });

        Assert.Contains(expected, result.Errors);
        Assert.Null(gateway.LoginRequest);
    }

    [UnitFact]
    public async Task GivenValidGoogleToken_WhenSigningIn_ThenConfiguredScopeAndTokenAreReturned()
    {
        var gateway = new StubGateway
        {
            GoogleResult = new(HeimdallAuthOutcome.Succeeded,
                new("google-token", ExpiresAt, true))
        };
        var handler = new GoogleSignInThroughApiCommandHandler(
            gateway, new(ScopeId)).Validated(new GoogleSignInThroughApiCommandValidator());

        var result = await handler.HandleAsync(new() { IdToken = "google-id-token" });

        Assert.Equal("google-token", result.Data?.Token);
        Assert.Equal(("google-id-token", ScopeId), gateway.GoogleRequest);
    }

    [UnitFact]
    public async Task GivenValidSecondFactor_WhenVerifying_ThenFullTokenIsReturned()
    {
        var gateway = new StubGateway
        {
            TwoFactorResult = new(HeimdallAuthOutcome.Succeeded,
                new("full-token", ExpiresAt, true))
        };
        var handler = new VerifyTwoFactorThroughApiCommandHandler(
            gateway).Validated(new VerifyTwoFactorThroughApiCommandValidator());

        var result = await handler.HandleAsync(new()
        {
            ChallengeToken = "challenge",
            RecoveryCode = "recovery"
        });

        Assert.Equal("full-token", result.Data?.Token);
        Assert.Equal(("challenge", null, "recovery"), gateway.TwoFactorRequest);
    }

    [UnitTheory]
    [InlineData("", null, null, HeimdallAuthMessages.ChallengeTokenRequired)]
    [InlineData("challenge", null, null, HeimdallAuthMessages.FactorRequired)]
    [InlineData("challenge", "123456", "recovery", HeimdallAuthMessages.FactorAmbiguous)]
    public async Task GivenMalformedSecondFactor_WhenVerifying_ThenValidationFails(
        string challenge,
        string? code,
        string? recoveryCode,
        string expected)
    {
        var gateway = new StubGateway();
        var handler = new VerifyTwoFactorThroughApiCommandHandler(
            gateway).Validated(new VerifyTwoFactorThroughApiCommandValidator());

        var result = await handler.HandleAsync(new()
        {
            ChallengeToken = challenge,
            Code = code,
            RecoveryCode = recoveryCode
        });

        Assert.Contains(expected, result.Errors);
        Assert.Null(gateway.TwoFactorRequest);
    }

    [UnitTheory]
    [InlineData(HeimdallAuthOutcome.Succeeded)]
    [InlineData(HeimdallAuthOutcome.Rejected)]
    [InlineData(HeimdallAuthOutcome.NotFound)]
    [InlineData(HeimdallAuthOutcome.InvalidRequest)]
    [InlineData(HeimdallAuthOutcome.Conflict)]
    public async Task GivenAnyChallengeOutcome_WhenResendingTheCode_ThenTheAnswerIsAlwaysTheSame(
        HeimdallAuthOutcome outcome)
    {
        // Given — a valid challenge, an unknown one, an expired one and one with no email
        // method are exactly the cases Heimdall reports through these outcomes.
        var gateway = new StubGateway
        {
            ResendResult = new(outcome, outcome == HeimdallAuthOutcome.Succeeded ? new object() : null)
        };
        var handler = new ResendTwoFactorChallengeCodeThroughApiCommandHandler(
            gateway).Validated(new ResendTwoFactorChallengeCodeThroughApiCommandValidator());

        // When
        var result = await handler.HandleAsync(new() { ChallengeToken = "challenge" });

        // Then — nothing here may vary with the outcome, or it becomes an oracle for whether
        // an address is registered and has email two-factor enabled.
        Assert.True(result.Success);
        Assert.Empty(result.Errors);
        Assert.NotNull(result.Data);
        Assert.Equal([HeimdallAuthMessages.ChallengeCodeResent], result.Messages);
        Assert.Equal("challenge", gateway.ResendChallengeToken);
    }

    [UnitFact]
    public async Task GivenHeimdallRateLimits_WhenResendingTheCode_ThenTooManyAttemptsIsReported()
    {
        // Given — a rate limit is about the caller's address, not about any account, so it
        // is reported rather than collapsed into the success answer.
        var gateway = new StubGateway
        {
            ResendResult = new(HeimdallAuthOutcome.RateLimited)
        };
        var handler = new ResendTwoFactorChallengeCodeThroughApiCommandHandler(
            gateway).Validated(new ResendTwoFactorChallengeCodeThroughApiCommandValidator());

        // When
        var result = await handler.HandleAsync(new() { ChallengeToken = "challenge" });

        // Then
        Assert.False(result.Success);
        Assert.Contains(HeimdallAuthMessages.TooManyAttempts, result.Errors);
        Assert.Null(result.Data);
    }

    [UnitFact]
    public async Task GivenHeimdallRateLimitsWithItsMessage_WhenResendingTheCode_ThenItIsRelayedWithTheWait()
    {
        var gateway = new StubGateway
        {
            ResendResult = new(HeimdallAuthOutcome.RateLimited)
            {
                Message = "Too many requests.",
                RetryAfterSeconds = 41
            }
        };
        var handler = new ResendTwoFactorChallengeCodeThroughApiCommandHandler(
            gateway).Validated(new ResendTwoFactorChallengeCodeThroughApiCommandValidator());

        var result = await handler.HandleAsync(new() { ChallengeToken = "challenge" });

        var relayed = Assert.IsAssignableFrom<IHeimdallRelayedRefusal>(result);
        Assert.Equal(HeimdallAuthOutcome.RateLimited, relayed.Outcome);
        Assert.Equal(41, relayed.RetryAfterSeconds);
        Assert.Equal(["Too many requests."], result.Errors);
        Assert.Null(result.Data);
    }

    [UnitFact]
    public async Task GivenHeimdallRateLimitsWithItsMessage_WhenLoggingIn_ThenTheMessageAndWaitAreRelayed()
    {
        var gateway = new StubGateway
        {
            LoginResult = new(HeimdallAuthOutcome.RateLimited)
            {
                Message = "Too many requests.",
                RetryAfterSeconds = 37
            }
        };
        var handler = new LoginThroughApiCommandHandler(
            gateway, new(ScopeId)).Validated(new LoginThroughApiCommandValidator());

        var result = await handler.HandleAsync(new()
        {
            Email = "user@example.test",
            Password = "secret"
        });

        var relayed = Assert.IsAssignableFrom<IHeimdallRelayedRefusal>(result);
        Assert.Equal(HeimdallAuthOutcome.RateLimited, relayed.Outcome);
        Assert.Equal(37, relayed.RetryAfterSeconds);
        Assert.Equal(["Too many requests."], result.Errors);
    }

    [UnitFact]
    public async Task GivenHeimdallRateLimitsWithoutAMessage_WhenLoggingIn_ThenFortunasMessageIsRelayed()
    {
        var gateway = new StubGateway { LoginResult = new(HeimdallAuthOutcome.RateLimited) };
        var handler = new LoginThroughApiCommandHandler(
            gateway, new(ScopeId)).Validated(new LoginThroughApiCommandValidator());

        var result = await handler.HandleAsync(new()
        {
            Email = "user@example.test",
            Password = "secret"
        });

        var relayed = Assert.IsAssignableFrom<IHeimdallRelayedRefusal>(result);
        Assert.Equal(HeimdallAuthOutcome.RateLimited, relayed.Outcome);
        Assert.Null(relayed.RetryAfterSeconds);
        Assert.Equal([HeimdallAuthMessages.TooManyAttempts], result.Errors);
    }

    [UnitFact]
    public async Task GivenHeimdallAnswersConflict_WhenSigningInWithGoogle_ThenItsMessageIsRelayedWithoutAWait()
    {
        var gateway = new StubGateway
        {
            GoogleResult = new(HeimdallAuthOutcome.Conflict)
            {
                Message = "An account with this email already exists.",
                RetryAfterSeconds = 30
            }
        };
        var handler = new GoogleSignInThroughApiCommandHandler(gateway, new(ScopeId));

        var result = await handler.HandleAsync(new() { IdToken = "id-token" });

        var relayed = Assert.IsAssignableFrom<IHeimdallRelayedRefusal>(result);
        Assert.Equal(HeimdallAuthOutcome.Conflict, relayed.Outcome);
        Assert.Null(relayed.RetryAfterSeconds);
        Assert.Equal(["An account with this email already exists."], result.Errors);
        Assert.Null(result.Data);
    }

    [UnitFact]
    public async Task GivenHeimdallAnswersConflictWithoutAMessage_WhenRegistering_ThenFortunasMessageIsRelayed()
    {
        var gateway = new StubGateway { RegisterResult = new(HeimdallAuthOutcome.Conflict) };
        var handler = new RegisterThroughApiCommandHandler(gateway, new(ScopeId));

        var result = await handler.HandleAsync(new()
        {
            Name = "New Person",
            Email = "new@example.test",
            Password = "a-long-secret"
        });

        var relayed = Assert.IsAssignableFrom<IHeimdallRelayedRefusal>(result);
        Assert.Equal(HeimdallAuthOutcome.Conflict, relayed.Outcome);
        Assert.Equal([HeimdallAuthMessages.IdentityConflict], result.Errors);
    }

    [UnitFact]
    public async Task GivenHeimdallRateLimits_WhenVerifyingTwoFactor_ThenTooManyAttemptsIsReturned()
    {
        var gateway = new StubGateway { TwoFactorResult = new(HeimdallAuthOutcome.RateLimited) };
        var handler = new VerifyTwoFactorThroughApiCommandHandler(
            gateway).Validated(new VerifyTwoFactorThroughApiCommandValidator());

        var result = await handler.HandleAsync(new()
        {
            ChallengeToken = "challenge",
            Code = "123456"
        });

        Assert.Equal([HeimdallAuthMessages.TooManyAttempts], result.Errors);
    }

    [UnitFact]
    public async Task GivenIdentityServiceIsDown_WhenResendingTheCode_ThenUnavailableIsReported()
    {
        // Given — unavailability says nothing about any account, so unlike every other
        // outcome it is reported rather than collapsed.
        var gateway = new StubGateway
        {
            ResendResult = new(HeimdallAuthOutcome.Unavailable)
        };
        var handler = new ResendTwoFactorChallengeCodeThroughApiCommandHandler(
            gateway).Validated(new ResendTwoFactorChallengeCodeThroughApiCommandValidator());

        // When
        var result = await handler.HandleAsync(new() { ChallengeToken = "challenge" });

        // Then
        Assert.False(result.Success);
        Assert.Contains(HeimdallAuthMessages.ServiceUnavailable, result.Errors);
        Assert.Null(result.Data);
    }

    [UnitFact]
    public async Task GivenNoChallengeToken_WhenResendingTheCode_ThenHeimdallIsNotCalled()
    {
        // Given
        var gateway = new StubGateway();
        var handler = new ResendTwoFactorChallengeCodeThroughApiCommandHandler(
            gateway).Validated(new ResendTwoFactorChallengeCodeThroughApiCommandValidator());

        // When
        var result = await handler.HandleAsync(new() { ChallengeToken = "  " });

        // Then
        Assert.Contains(HeimdallAuthMessages.ChallengeTokenRequired, result.Errors);
        Assert.Equal(0, gateway.ResendCalls);
    }

    [UnitFact]
    public async Task GivenAuthenticatedGoogleSession_WhenSigningOut_ThenBearerTokenIsForwarded()
    {
        var gateway = new StubGateway
        {
            SignOutResult = new(HeimdallAuthOutcome.Succeeded, new object())
        };
        var handler = new GoogleSignOutThroughApiCommandHandler(gateway);

        var result = await handler.HandleAsync(new() { BearerToken = "bearer-token" });

        Assert.Equal("bearer-token", gateway.SignOutToken);
        Assert.NotNull(result.Data);
        Assert.Contains(HeimdallAuthMessages.SignedOutSuccessfully, result.Messages);
    }

    [UnitFact]
    public async Task GivenAnyAddress_WhenRegistering_ThenConfiguredScopeIsUsedAndAnsweredGenerically()
    {
        var gateway = new StubGateway
        {
            RegisterResult = new(HeimdallAuthOutcome.Succeeded, new HeimdallRegistrationResult(false))
        };
        var handler = new RegisterThroughApiCommandHandler(gateway, new(ScopeId))
            .Validated(new RegisterThroughApiCommandValidator());

        var result = await handler.HandleAsync(new()
        {
            Name = "  New Person ",
            Email = " new@example.test ",
            Password = " keep spaces "
        });

        Assert.True(result.Success);
        Assert.Contains(HeimdallAuthMessages.RegistrationRequested, result.Messages);
        // Name and address are trimmed; the password is forwarded exactly as typed.
        Assert.Equal(("New Person", "new@example.test", " keep spaces ", ScopeId), gateway.RegisterRequest);
    }

    [UnitFact]
    public async Task GivenAClosedScope_WhenRegistering_ThenRegistrationUnavailable()
    {
        var gateway = new StubGateway { RegisterResult = new(HeimdallAuthOutcome.Closed) };
        var handler = new RegisterThroughApiCommandHandler(gateway, new(ScopeId))
            .Validated(new RegisterThroughApiCommandValidator());

        var result = await handler.HandleAsync(new()
        {
            Name = "New Person",
            Email = "new@example.test",
            Password = "a-long-secret"
        });

        Assert.Contains(HeimdallAuthMessages.RegistrationUnavailable, result.Errors);
    }

    [UnitFact]
    public async Task GivenACodeThatCreatesTheAccount_WhenRegistering_ThenAccountCreatedIsAnsweredWithoutAPersonId()
    {
        var gateway = new StubGateway
        {
            RegisterResult = new(HeimdallAuthOutcome.Succeeded, new HeimdallRegistrationResult(true))
        };
        var handler = new RegisterThroughApiCommandHandler(gateway, new(ScopeId))
            .Validated(new RegisterThroughApiCommandValidator());

        var result = await handler.HandleAsync(new()
        {
            Name = "New Person",
            Email = "new@example.test",
            Password = "a-long-secret",
            InvitationCode = "  ABCD-EFGH-JKMN "
        });

        Assert.True(result.Success);
        Assert.Equal([HeimdallAuthMessages.AccountCreated], result.Messages);
        Assert.Equal("Your account is ready. You can sign in now.", HeimdallAuthMessages.AccountCreated);
        Assert.Equal("ABCD-EFGH-JKMN", gateway.RegisterInvitationCode);
        Assert.Equal(1, gateway.RegisterCalls);
        Assert.Empty(typeof(RegisterThroughApiCommandOutput).GetProperties(
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly));
    }

    [UnitTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task GivenNoCode_WhenRegistering_ThenNoCodeIsSentAndTheEmailIsAwaited(string? code)
    {
        var gateway = new StubGateway
        {
            RegisterResult = new(HeimdallAuthOutcome.Succeeded, new HeimdallRegistrationResult(false))
        };
        var handler = new RegisterThroughApiCommandHandler(gateway, new(ScopeId))
            .Validated(new RegisterThroughApiCommandValidator());

        var result = await handler.HandleAsync(new()
        {
            Name = "New Person",
            Email = "new@example.test",
            Password = "a-long-secret",
            InvitationCode = code
        });

        Assert.True(result.Success);
        Assert.Equal([HeimdallAuthMessages.RegistrationRequested], result.Messages);
        Assert.Equal(1, gateway.RegisterCalls);
        Assert.Null(gateway.RegisterInvitationCode);
    }

    [UnitFact]
    public async Task GivenAnInviteOnlyScope_WhenRegisteringWithoutACode_ThenTheClientIsToldToAskForOne()
    {
        var gateway = new StubGateway { RegisterResult = new(HeimdallAuthOutcome.InvitationRequired) };
        var handler = new RegisterThroughApiCommandHandler(gateway, new(ScopeId))
            .Validated(new RegisterThroughApiCommandValidator());

        var result = await handler.HandleAsync(new()
        {
            Name = "New Person",
            Email = "new@example.test",
            Password = "a-long-secret"
        });

        Assert.Equal([HeimdallAuthMessages.RegistrationByInvitationOnly], result.Errors);
    }

    [UnitTheory]
    [InlineData("This invitation code is not valid.", "This invitation code is not valid.")]
    [InlineData("A message Heimdall chose.", "A message Heimdall chose.")]
    [InlineData(null, HeimdallAuthMessages.InvitationCodeInvalid)]
    public async Task GivenACodeHeimdallRefuses_WhenRegistering_ThenHeimdallsMessageIsRelayed(
        string? heimdallMessage, string expected)
    {
        var gateway = new StubGateway
        {
            RegisterResult = new(HeimdallAuthOutcome.InvalidRequest) { Message = heimdallMessage }
        };
        var handler = new RegisterThroughApiCommandHandler(gateway, new(ScopeId))
            .Validated(new RegisterThroughApiCommandValidator());

        var result = await handler.HandleAsync(new()
        {
            Name = "New Person",
            Email = "new@example.test",
            Password = "a-long-secret",
            InvitationCode = "ABCD-EFGH-JKMN"
        });

        Assert.Equal([expected], result.Errors);
        Assert.Equal("This invitation code is not valid.", HeimdallAuthMessages.InvitationCodeInvalid);
        Assert.DoesNotContain("ABCD-EFGH-JKMN", string.Join(' ', result.Errors), StringComparison.Ordinal);
    }

    [UnitTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task GivenNoCodeAndHeimdallNamesItsRefusal_WhenRegistering_ThenTheGenericRefusalIsKept(string? code)
    {
        var gateway = new StubGateway
        {
            RegisterResult = new(HeimdallAuthOutcome.InvalidRequest) { Message = "Name is required." }
        };
        var handler = new RegisterThroughApiCommandHandler(gateway, new(ScopeId))
            .Validated(new RegisterThroughApiCommandValidator());

        // A blank code is no code: Heimdall's refusal is not taken for an answer to one.
        var result = await handler.HandleAsync(new()
        {
            Name = "New Person",
            Email = "new@example.test",
            Password = "a-long-secret",
            InvitationCode = code
        });

        Assert.Equal([HeimdallAuthMessages.RequestRejected], result.Errors);
    }

    [UnitFact]
    public async Task GivenACodeForAnAddressAlreadyHeld_WhenRegistering_ThenHeimdallsConflictIsRelayed()
    {
        const string held = "This address already has an account. Sign in instead.";
        var gateway = new StubGateway
        {
            RegisterResult = new(HeimdallAuthOutcome.Conflict) { Message = held }
        };
        var handler = new RegisterThroughApiCommandHandler(gateway, new(ScopeId))
            .Validated(new RegisterThroughApiCommandValidator());

        var result = await handler.HandleAsync(new()
        {
            Name = "New Person",
            Email = "new@example.test",
            Password = "a-long-secret",
            InvitationCode = "ABCD-EFGH-JKMN"
        });

        var relayed = Assert.IsAssignableFrom<IHeimdallRelayedRefusal>(result);
        Assert.Equal(HeimdallAuthOutcome.Conflict, relayed.Outcome);
        Assert.Equal([held], result.Errors);
    }

    [UnitTheory]
    [InlineData(64, true)]
    [InlineData(65, false)]
    public async Task GivenACodeOfSomeLength_WhenRegistering_ThenOnlyOneOver64CharactersIsRefused(
        int length, bool forwarded)
    {
        var gateway = new StubGateway
        {
            RegisterResult = new(HeimdallAuthOutcome.Succeeded, new HeimdallRegistrationResult(true))
        };
        var handler = new RegisterThroughApiCommandHandler(gateway, new(ScopeId))
            .Validated(new RegisterThroughApiCommandValidator());
        var code = new string('A', length);

        var result = await handler.HandleAsync(new()
        {
            Name = "New Person",
            Email = "new@example.test",
            Password = "a-long-secret",
            InvitationCode = $" {code} "
        });

        Assert.Equal(forwarded, result.Success);
        Assert.Equal(forwarded ? 1 : 0, gateway.RegisterCalls);
        if (!forwarded)
        {
            Assert.Equal([HeimdallAuthMessages.InvitationCodeTooLong], result.Errors);
        }
    }

    [UnitFact]
    public async Task GivenACode_WhenSigningInWithGoogle_ThenItIsPassedTrimmedWithTheConfiguredScope()
    {
        var gateway = new StubGateway
        {
            GoogleResult = new(HeimdallAuthOutcome.Succeeded, new("google-token", ExpiresAt, true))
        };
        var handler = new GoogleSignInThroughApiCommandHandler(gateway, new(ScopeId))
            .Validated(new GoogleSignInThroughApiCommandValidator());

        var result = await handler.HandleAsync(new()
        {
            IdToken = "google-id-token",
            InvitationCode = " ABCD-EFGH-JKMN "
        });

        // Heimdall decides whether the code is needed: a Google user who already has an account signs in
        // as without one, and Fortuna answers that sign-in exactly as it answers any other.
        Assert.Equal("google-token", result.Data?.Token);
        Assert.Equal([HeimdallAuthMessages.AuthenticatedSuccessfully], result.Messages);
        Assert.Equal(("google-id-token", ScopeId), gateway.GoogleRequest);
        Assert.Equal("ABCD-EFGH-JKMN", gateway.GoogleInvitationCode);
    }

    [UnitTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task GivenNoCode_WhenSigningInWithGoogle_ThenNoCodeIsSent(string? code)
    {
        var gateway = new StubGateway
        {
            GoogleResult = new(HeimdallAuthOutcome.Succeeded, new("google-token", ExpiresAt, true))
        };
        var handler = new GoogleSignInThroughApiCommandHandler(gateway, new(ScopeId))
            .Validated(new GoogleSignInThroughApiCommandValidator());

        var result = await handler.HandleAsync(new() { IdToken = "google-id-token", InvitationCode = code });

        Assert.True(result.Success);
        Assert.NotNull(gateway.GoogleRequest);
        Assert.Null(gateway.GoogleInvitationCode);
    }

    [UnitFact]
    public async Task GivenAnInviteOnlyScope_WhenSigningUpWithGoogleWithoutACode_ThenTheClientIsToldToAskForOne()
    {
        var gateway = new StubGateway { GoogleResult = new(HeimdallAuthOutcome.InvitationRequired) };
        var handler = new GoogleSignInThroughApiCommandHandler(gateway, new(ScopeId))
            .Validated(new GoogleSignInThroughApiCommandValidator());

        var result = await handler.HandleAsync(new() { IdToken = "google-id-token" });

        Assert.Equal([HeimdallAuthMessages.RegistrationByInvitationOnly], result.Errors);
    }

    [UnitTheory]
    [InlineData("This invitation code is not valid.", "This invitation code is not valid.")]
    [InlineData(null, HeimdallAuthMessages.InvitationCodeInvalid)]
    public async Task GivenACodeHeimdallRefuses_WhenSigningInWithGoogle_ThenHeimdallsMessageIsRelayed(
        string? heimdallMessage, string expected)
    {
        var gateway = new StubGateway
        {
            GoogleResult = new(HeimdallAuthOutcome.InvalidRequest) { Message = heimdallMessage }
        };
        var handler = new GoogleSignInThroughApiCommandHandler(gateway, new(ScopeId))
            .Validated(new GoogleSignInThroughApiCommandValidator());

        var result = await handler.HandleAsync(new()
        {
            IdToken = "google-id-token",
            InvitationCode = "ABCD-EFGH-JKMN"
        });

        Assert.Equal([expected], result.Errors);
    }

    [UnitTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task GivenNoCodeAndHeimdallNamesItsRefusal_WhenSigningInWithGoogle_ThenTheGenericRefusalIsKept(
        string? code)
    {
        var gateway = new StubGateway
        {
            GoogleResult = new(HeimdallAuthOutcome.InvalidRequest) { Message = "Google ID token is invalid." }
        };
        var handler = new GoogleSignInThroughApiCommandHandler(gateway, new(ScopeId))
            .Validated(new GoogleSignInThroughApiCommandValidator());

        // A blank code is no code: Heimdall's refusal is not taken for an answer to one.
        var result = await handler.HandleAsync(new() { IdToken = "google-id-token", InvitationCode = code });

        Assert.Equal([HeimdallAuthMessages.AuthenticationRejected], result.Errors);
    }

    [UnitTheory]
    [InlineData(64, true)]
    [InlineData(65, false)]
    public async Task GivenACodeOfSomeLength_WhenSigningInWithGoogle_ThenOnlyOneOver64CharactersIsRefused(
        int length, bool forwarded)
    {
        var gateway = new StubGateway
        {
            GoogleResult = new(HeimdallAuthOutcome.Succeeded, new("google-token", ExpiresAt, true))
        };
        var handler = new GoogleSignInThroughApiCommandHandler(gateway, new(ScopeId))
            .Validated(new GoogleSignInThroughApiCommandValidator());

        var result = await handler.HandleAsync(new()
        {
            IdToken = "google-id-token",
            InvitationCode = new string('A', length)
        });

        Assert.Equal(forwarded, result.Success);
        Assert.Equal(forwarded, gateway.GoogleRequest is not null);
        if (!forwarded)
        {
            Assert.Equal([HeimdallAuthMessages.InvitationCodeTooLong], result.Errors);
        }
    }

    [UnitFact]
    public async Task GivenACode_WhenChecked_ThenItIsSentWithTheConfiguredScopeAndHeimdallsAnswerReturned()
    {
        var expiresAt = new DateTime(2026, 12, 9, 10, 30, 0, DateTimeKind.Utc);
        var gateway = new StubGateway
        {
            CheckResult = new(HeimdallAuthOutcome.Succeeded, new HeimdallInvitationCheckResult(true, expiresAt))
        };
        var handler = new CheckInvitationCodeThroughApiCommandHandler(gateway, new(ScopeId))
            .Validated(new CheckInvitationCodeThroughApiCommandValidator());

        // The gateway, which sends every invitation code normalised, trims it (HeimdallAuthGatewayTests).
        var result = await handler.HandleAsync(new() { Code = " ABCD-EFGH-JKMN " });

        Assert.True(result.Success);
        Assert.True(result.Data?.Valid);
        Assert.Equal(expiresAt, result.Data?.ExpiresAt);
        Assert.Equal([HeimdallAuthMessages.InvitationCodeChecked], result.Messages);
        Assert.Equal((" ABCD-EFGH-JKMN ", ScopeId), gateway.CheckRequest);
    }

    [UnitFact]
    public async Task GivenACodeHeimdallWouldNotAccept_WhenChecked_ThenNotValidWithNoExpiryIsReturned()
    {
        var gateway = new StubGateway
        {
            CheckResult = new(HeimdallAuthOutcome.Succeeded, new HeimdallInvitationCheckResult(false, null))
        };
        var handler = new CheckInvitationCodeThroughApiCommandHandler(gateway, new(ScopeId))
            .Validated(new CheckInvitationCodeThroughApiCommandValidator());

        var result = await handler.HandleAsync(new() { Code = "ABCD-EFGH-JKMN" });

        Assert.True(result.Success);
        Assert.False(result.Data?.Valid);
        Assert.Null(result.Data?.ExpiresAt);
    }

    [UnitFact]
    public void GivenTheCheckOutput_WhenInspected_ThenItCarriesOnlyValidityAndExpiry()
    {
        // FR-ID-52: never an address, nor anything else Heimdall might know of the invitation.
        var properties = typeof(CheckInvitationCodeThroughApiCommandOutput)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Select(property => property.Name)
            .Order(StringComparer.Ordinal);

        Assert.Equal(["ExpiresAt", "Valid"], properties);
    }

    [UnitTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task GivenNoCode_WhenChecked_ThenTheCodeIsRequiredAndHeimdallIsNotCalled(string? code)
    {
        var gateway = new StubGateway();
        var handler = new CheckInvitationCodeThroughApiCommandHandler(gateway, new(ScopeId))
            .Validated(new CheckInvitationCodeThroughApiCommandValidator());

        var result = await handler.HandleAsync(new() { Code = code! });

        Assert.False(result.Success);
        Assert.Equal([HeimdallAuthMessages.InvitationCodeRequired], result.Errors);
        Assert.Equal(0, gateway.CheckCalls);
    }

    [UnitTheory]
    [InlineData(64, true)]
    [InlineData(65, false)]
    public async Task GivenACodeOfSomeLength_WhenChecked_ThenOnlyOneOver64CharactersIsRefused(
        int length, bool forwarded)
    {
        var gateway = new StubGateway
        {
            CheckResult = new(HeimdallAuthOutcome.Succeeded, new HeimdallInvitationCheckResult(false, null))
        };
        var handler = new CheckInvitationCodeThroughApiCommandHandler(gateway, new(ScopeId))
            .Validated(new CheckInvitationCodeThroughApiCommandValidator());
        var code = new string('A', length);

        var result = await handler.HandleAsync(new() { Code = $" {code} " });

        Assert.Equal(forwarded, result.Success);
        Assert.Equal(forwarded ? 1 : 0, gateway.CheckCalls);
        if (!forwarded)
        {
            Assert.Equal([HeimdallAuthMessages.InvitationCodeTooLong], result.Errors);
        }
    }

    [UnitTheory]
    [InlineData(HeimdallAuthOutcome.Unavailable)]
    [InlineData(HeimdallAuthOutcome.InvalidRequest)]
    [InlineData(HeimdallAuthOutcome.Rejected)]
    [InlineData(HeimdallAuthOutcome.NotFound)]
    [InlineData(HeimdallAuthOutcome.Conflict)]
    public async Task GivenHeimdallRefusesACheck_WhenACodeIsChecked_ThenTheServiceIsUnavailableWithoutTheCode(
        HeimdallAuthOutcome outcome)
    {
        // Heimdall answers any code valid: false, so a refusal of a code Fortuna validated is Fortuna's
        // misconfiguration (or a proxy's), never the caller's fault; Heimdall's own text is not relayed.
        var gateway = new StubGateway { CheckResult = new(outcome) { Message = "Heimdall's own refusal." } };
        var handler = new CheckInvitationCodeThroughApiCommandHandler(gateway, new(ScopeId))
            .Validated(new CheckInvitationCodeThroughApiCommandValidator());

        var result = await handler.HandleAsync(new() { Code = "ABCD-EFGH-JKMN" });

        Assert.Equal([HeimdallAuthMessages.ServiceUnavailable], result.Errors);
        Assert.Null(result.Data);
        Assert.IsNotAssignableFrom<IHeimdallRelayedRefusal>(result);
        Assert.DoesNotContain("ABCD-EFGH-JKMN", string.Join(' ', result.Errors), StringComparison.Ordinal);
    }

    [UnitFact]
    public async Task GivenHeimdallRateLimitsACheck_WhenACodeIsChecked_ThenTheMessageAndWaitAreRelayed()
    {
        var gateway = new StubGateway
        {
            CheckResult = new(HeimdallAuthOutcome.RateLimited)
            {
                Message = "Too many requests.",
                RetryAfterSeconds = 29
            }
        };
        var handler = new CheckInvitationCodeThroughApiCommandHandler(gateway, new(ScopeId))
            .Validated(new CheckInvitationCodeThroughApiCommandValidator());

        var result = await handler.HandleAsync(new() { Code = "ABCD-EFGH-JKMN" });

        var relayed = Assert.IsAssignableFrom<IHeimdallRelayedRefusal>(result);
        Assert.Equal(HeimdallAuthOutcome.RateLimited, relayed.Outcome);
        Assert.Equal(29, relayed.RetryAfterSeconds);
        Assert.Equal(["Too many requests."], result.Errors);
    }

    [UnitTheory]
    [InlineData(RegistrationMode.Closed)]
    [InlineData(RegistrationMode.InviteOnly)]
    [InlineData(RegistrationMode.OpenWithInvites)]
    [InlineData(RegistrationMode.OpenWithoutInvites)]
    public async Task GivenAMode_WhenLookedUp_ThenTheConfiguredScopeIsAskedAndItsModeReturned(RegistrationMode mode)
    {
        var gateway = new StubGateway
        {
            ModeResult = new(HeimdallAuthOutcome.Succeeded, new HeimdallRegistrationModeResult(mode))
        };
        var handler = new GetRegistrationModeThroughApiCommandHandler(gateway, new(ScopeId));

        var result = await handler.HandleAsync(new());

        Assert.True(result.Success);
        Assert.Equal(mode, result.Data?.Mode);
        Assert.Equal([HeimdallAuthMessages.RegistrationModeReturned], result.Messages);
        Assert.Equal(ScopeId, gateway.ModeScopeId);
    }

    [UnitTheory]
    [InlineData(HeimdallAuthOutcome.Unavailable)]
    [InlineData(HeimdallAuthOutcome.InvalidRequest)]
    [InlineData(HeimdallAuthOutcome.Rejected)]
    [InlineData(HeimdallAuthOutcome.NotFound)]
    [InlineData(HeimdallAuthOutcome.Conflict)]
    public async Task GivenHeimdallGivesNoMode_WhenLookedUp_ThenTheServiceIsUnavailable(HeimdallAuthOutcome outcome)
    {
        // The caller sent nothing to refuse: whatever kept Heimdall from naming Fortuna's mode is Fortuna's.
        var gateway = new StubGateway { ModeResult = new(outcome) { Message = "Heimdall's own refusal." } };
        var handler = new GetRegistrationModeThroughApiCommandHandler(gateway, new(ScopeId));

        var result = await handler.HandleAsync(new());

        Assert.Equal([HeimdallAuthMessages.ServiceUnavailable], result.Errors);
        Assert.Null(result.Data);
        Assert.IsNotAssignableFrom<IHeimdallRelayedRefusal>(result);
    }

    [UnitFact]
    public async Task GivenHeimdallRateLimitsALookup_WhenTheModeIsLookedUp_ThenTheMessageAndWaitAreRelayed()
    {
        var gateway = new StubGateway
        {
            ModeResult = new(HeimdallAuthOutcome.RateLimited)
            {
                Message = "Too many requests.",
                RetryAfterSeconds = 31
            }
        };
        var handler = new GetRegistrationModeThroughApiCommandHandler(gateway, new(ScopeId));

        var result = await handler.HandleAsync(new());

        var relayed = Assert.IsAssignableFrom<IHeimdallRelayedRefusal>(result);
        Assert.Equal(HeimdallAuthOutcome.RateLimited, relayed.Outcome);
        Assert.Equal(31, relayed.RetryAfterSeconds);
        Assert.Equal(["Too many requests."], result.Errors);
    }

    [UnitTheory]
    [InlineData(HeimdallAuthOutcome.Unavailable, HeimdallAuthMessages.ServiceUnavailable)]
    [InlineData(HeimdallAuthOutcome.InvalidRequest, HeimdallAuthMessages.RequestRejected)]
    [InlineData(HeimdallAuthOutcome.RateLimited, HeimdallAuthMessages.TooManyAttempts)]
    public async Task GivenHeimdallFails_WhenRegistering_ThenTheSafeMessageIsReturned(
        HeimdallAuthOutcome outcome, string expected)
    {
        var gateway = new StubGateway { RegisterResult = new(outcome) };
        var handler = new RegisterThroughApiCommandHandler(gateway, new(ScopeId))
            .Validated(new RegisterThroughApiCommandValidator());

        var result = await handler.HandleAsync(new()
        {
            Name = "New Person",
            Email = "new@example.test",
            Password = "a-long-secret"
        });

        Assert.Contains(expected, result.Errors);
    }

    [UnitTheory]
    [InlineData("", "new@example.test", "a-long-secret", HeimdallAuthMessages.NameRequired)]
    [InlineData("New Person", "not-an-address", "a-long-secret", HeimdallAuthMessages.EmailInvalid)]
    [InlineData("New Person", "new@example.test", "1234567", HeimdallAuthMessages.PasswordTooShort)]
    [InlineData("New Person", "new@example.test", "", HeimdallAuthMessages.PasswordRequired)]
    public async Task GivenMalformedInput_WhenRegistering_ThenRejectedWithoutCallingHeimdall(
        string name, string email, string password, string expected)
    {
        var gateway = new StubGateway();
        var handler = new RegisterThroughApiCommandHandler(gateway, new(ScopeId))
            .Validated(new RegisterThroughApiCommandValidator());

        var result = await handler.HandleAsync(new() { Name = name, Email = email, Password = password });

        Assert.Contains(expected, result.Errors);
        Assert.Null(gateway.RegisterRequest);
    }

    [UnitFact]
    public async Task GivenANameOf201Characters_WhenRegistering_ThenNameTooLong()
    {
        var gateway = new StubGateway();
        var handler = new RegisterThroughApiCommandHandler(gateway, new(ScopeId))
            .Validated(new RegisterThroughApiCommandValidator());

        var result = await handler.HandleAsync(new()
        {
            Name = new string('a', 201),
            Email = "new@example.test",
            Password = "a-long-secret"
        });

        Assert.Contains(HeimdallAuthMessages.NameTooLong, result.Errors);
    }

    [UnitFact]
    public async Task GivenANameOfExactly200Characters_WhenRegistering_ThenItIsForwarded()
    {
        var gateway = new StubGateway
        {
            RegisterResult = new(HeimdallAuthOutcome.Succeeded, new HeimdallRegistrationResult(false))
        };
        var handler = new RegisterThroughApiCommandHandler(gateway, new(ScopeId))
            .Validated(new RegisterThroughApiCommandValidator());
        var name = new string('a', 200);

        var result = await handler.HandleAsync(new()
        {
            Name = name,
            Email = "new@example.test",
            Password = "a-long-secret"
        });

        Assert.True(result.Success);
        Assert.Equal(name, gateway.RegisterRequest?.Name);
    }

    [UnitFact]
    public async Task GivenA200CharacterNamePaddedWithSpaces_WhenRegistering_ThenItIsForwardedTrimmed()
    {
        var gateway = new StubGateway
        {
            RegisterResult = new(HeimdallAuthOutcome.Succeeded, new HeimdallRegistrationResult(false))
        };
        var handler = new RegisterThroughApiCommandHandler(gateway, new(ScopeId))
            .Validated(new RegisterThroughApiCommandValidator());
        var name = new string('a', 200);

        var result = await handler.HandleAsync(new()
        {
            Name = $"   {name}   ",
            Email = "new@example.test",
            Password = "a-long-secret"
        });

        Assert.True(result.Success);
        Assert.Equal(name, gateway.RegisterRequest?.Name);
    }

    [UnitFact]
    public async Task GivenAWhitespaceOnlyName_WhenRegistering_ThenNameRequiredAndHeimdallIsNotCalled()
    {
        var gateway = new StubGateway();
        var handler = new RegisterThroughApiCommandHandler(gateway, new(ScopeId))
            .Validated(new RegisterThroughApiCommandValidator());

        var result = await handler.HandleAsync(new()
        {
            Name = "     ",
            Email = "new@example.test",
            Password = "a-long-secret"
        });

        Assert.Contains(HeimdallAuthMessages.NameRequired, result.Errors);
        Assert.Null(gateway.RegisterRequest);
    }

    [UnitFact]
    public async Task GivenAnEmailOf256Characters_WhenRegistering_ThenItIsForwarded()
    {
        var gateway = new StubGateway
        {
            RegisterResult = new(HeimdallAuthOutcome.Succeeded, new HeimdallRegistrationResult(false))
        };
        var handler = new RegisterThroughApiCommandHandler(gateway, new(ScopeId))
            .Validated(new RegisterThroughApiCommandValidator());
        var email = EmailOfLength(256);

        var result = await handler.HandleAsync(new()
        {
            Name = "New Person",
            Email = email,
            Password = "a-long-secret"
        });

        Assert.True(result.Success);
        Assert.Equal(email, gateway.RegisterRequest?.Email);
    }

    [UnitFact]
    public async Task GivenAnEmailOf257Characters_WhenRegistering_ThenEmailTooLongAndHeimdallIsNotCalled()
    {
        var gateway = new StubGateway();
        var handler = new RegisterThroughApiCommandHandler(gateway, new(ScopeId))
            .Validated(new RegisterThroughApiCommandValidator());

        var result = await handler.HandleAsync(new()
        {
            Name = "New Person",
            Email = EmailOfLength(257),
            Password = "a-long-secret"
        });

        Assert.Contains(HeimdallAuthMessages.EmailTooLong, result.Errors);
        Assert.Null(gateway.RegisterRequest);
    }

    [UnitTheory]
    [InlineData(HeimdallAuthOutcome.Closed)]
    // Only the sign-up handlers know what an invitation outcome means; anywhere else it is unexpected.
    [InlineData(HeimdallAuthOutcome.InvitationRequired)]
    [InlineData((HeimdallAuthOutcome)99)]
    public async Task GivenAnOutcomeTheHelperDoesNotKnow_WhenLoggingIn_ThenServiceUnavailableWithoutThrowing(
        HeimdallAuthOutcome outcome)
    {
        var gateway = new StubGateway { LoginResult = new(outcome) };
        var handler = new LoginThroughApiCommandHandler(
            gateway, new(ScopeId)).Validated(new LoginThroughApiCommandValidator());

        var result = await handler.HandleAsync(new()
        {
            Email = "user@example.test",
            Password = "secret"
        });

        Assert.Contains(HeimdallAuthMessages.ServiceUnavailable, result.Errors);
    }

    private static string EmailOfLength(int length)
    {
        const string suffix = "@example.test";

        return new string('a', length - suffix.Length) + suffix;
    }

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
        public (string Email, string Password, Guid ScopeId)? LoginRequest { get; private set; }
        public (string IdToken, Guid ScopeId)? GoogleRequest { get; private set; }
        public (string Challenge, string? Code, string? RecoveryCode)? TwoFactorRequest { get; private set; }
        public string? SignOutToken { get; private set; }
        public HeimdallAuthResult<object> ResendResult { get; init; } =
            new(HeimdallAuthOutcome.Rejected);
        public string? ResendChallengeToken { get; private set; }
        public int ResendCalls { get; private set; }
        public HeimdallAuthResult<HeimdallRegistrationResult> RegisterResult { get; init; } =
            new(HeimdallAuthOutcome.Rejected);
        public (string Name, string Email, string Password, Guid ScopeId)? RegisterRequest { get; private set; }
        public string? RegisterInvitationCode { get; private set; }
        public int RegisterCalls { get; private set; }
        public string? GoogleInvitationCode { get; private set; }
        public HeimdallAuthResult<HeimdallInvitationCheckResult> CheckResult { get; init; } =
            new(HeimdallAuthOutcome.Rejected);
        public (string Code, Guid ScopeId)? CheckRequest { get; private set; }
        public int CheckCalls { get; private set; }
        public HeimdallAuthResult<HeimdallRegistrationModeResult> ModeResult { get; init; } =
            new(HeimdallAuthOutcome.Rejected);
        public Guid? ModeScopeId { get; private set; }

        public Task<HeimdallAuthResult<HeimdallRegistrationResult>> RegisterAsync(
            string name, string email, string password, Guid scopeId, string? invitationCode,
            CancellationToken cancellationToken)
        {
            RegisterCalls++;
            RegisterRequest = (name, email, password, scopeId);
            RegisterInvitationCode = invitationCode;

            return Task.FromResult(RegisterResult);
        }

        public Task<HeimdallAuthResult<object>> ResendTwoFactorChallengeCodeAsync(
            string challengeToken, CancellationToken cancellationToken)
        {
            ResendChallengeToken = challengeToken;
            ResendCalls++;

            return Task.FromResult(ResendResult);
        }

        public Task<HeimdallAuthResult<HeimdallLoginResult>> LoginAsync(
            string email, string password, Guid scopeId, CancellationToken cancellationToken)
        {
            LoginRequest = (email, password, scopeId);

            return Task.FromResult(LoginResult);
        }

        public Task<HeimdallAuthResult<HeimdallGoogleSignInResult>> GoogleSignInAsync(
            string idToken, Guid scopeId, string? invitationCode, CancellationToken cancellationToken)
        {
            GoogleRequest = (idToken, scopeId);
            GoogleInvitationCode = invitationCode;

            return Task.FromResult(GoogleResult);
        }

        public Task<HeimdallAuthResult<HeimdallTwoFactorVerificationResult>> VerifyTwoFactorAsync(
            string challengeToken, string? code, string? recoveryCode,
            CancellationToken cancellationToken)
        {
            TwoFactorRequest = (challengeToken, code, recoveryCode);

            return Task.FromResult(TwoFactorResult);
        }

        public Task<HeimdallAuthResult<object>> GoogleSignOutAsync(
            string bearerToken, CancellationToken cancellationToken)
        {
            SignOutToken = bearerToken;

            return Task.FromResult(SignOutResult);
        }

        public Task<HeimdallAuthResult<object>> RequestPasswordRecoveryAsync(
            string email, Guid scopeId, CancellationToken cancellationToken) =>
            Task.FromResult(new HeimdallAuthResult<object>(HeimdallAuthOutcome.Rejected));

        public Task<HeimdallAuthResult<object>> ResetPasswordAsync(
            string token, string newPassword, CancellationToken cancellationToken) =>
            Task.FromResult(new HeimdallAuthResult<object>(HeimdallAuthOutcome.Rejected));

        public Task<HeimdallAuthResult<object>> VerifyEmailAsync(
            string token, string? password, CancellationToken cancellationToken) =>
            Task.FromResult(new HeimdallAuthResult<object>(HeimdallAuthOutcome.Rejected));

        public Task<HeimdallAuthResult<object>> ResendVerificationAsync(
            string bearerToken, CancellationToken cancellationToken) =>
            Task.FromResult(new HeimdallAuthResult<object>(HeimdallAuthOutcome.Rejected));

        public Task<HeimdallAuthResult<HeimdallTwoFactorStatusResult>> GetTwoFactorStatusAsync(
            string bearerToken, CancellationToken cancellationToken) =>
            Task.FromResult(new HeimdallAuthResult<HeimdallTwoFactorStatusResult>(
                HeimdallAuthOutcome.Rejected));

        public Task<HeimdallAuthResult<HeimdallTwoFactorSetupResult>> EnableTwoFactorAsync(
            IReadOnlyCollection<string> methods, string bearerToken,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HeimdallAuthResult<HeimdallTwoFactorSetupResult>(
                HeimdallAuthOutcome.Rejected));

        public Task<HeimdallAuthResult<HeimdallRecoveryCodesResult>> ConfirmTwoFactorAsync(
            string? appCode, string? emailCode, string bearerToken,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HeimdallAuthResult<HeimdallRecoveryCodesResult>(
                HeimdallAuthOutcome.Rejected));

        public Task<HeimdallAuthResult<HeimdallTwoFactorDisabledResult>> DisableTwoFactorAsync(
            string password, string? code, string? recoveryCode, string bearerToken,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HeimdallAuthResult<HeimdallTwoFactorDisabledResult>(
                HeimdallAuthOutcome.Rejected));

        public Task<HeimdallAuthResult<HeimdallRecoveryCodesResult>> RegenerateRecoveryCodesAsync(
            string? code, string? recoveryCode, string bearerToken,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HeimdallAuthResult<HeimdallRecoveryCodesResult>(
                HeimdallAuthOutcome.Rejected));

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
            ModeScopeId = scopeId;

            return Task.FromResult(ModeResult);
        }
    }
}
