using ArturRios.Fortuna.Command.Input;
using ArturRios.Fortuna.Command.Output;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Security;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;

namespace ArturRios.Fortuna.Command.Handlers;

public sealed record HeimdallAuthOptions(Guid ScopeId);

public sealed class LoginThroughApiCommandHandler(
    IHeimdallAuthGateway gateway,
    HeimdallAuthOptions options)
    : ICommandHandlerAsync<LoginThroughApiCommand, LoginThroughApiCommandOutput>
{
    public async Task<DataOutput<LoginThroughApiCommandOutput?>> HandleAsync(
        LoginThroughApiCommand command,
        CancellationToken cancellationToken = default)
    {
        var result = await gateway.LoginAsync(
            command.Email.Trim(), command.Password, options.ScopeId, cancellationToken);
        if (result.Outcome != HeimdallAuthOutcome.Succeeded)
        {
            return Failure<LoginThroughApiCommandOutput>(result,
                HeimdallAuthMessages.AuthenticationRejected);
        }

        var data = result.Data!;

        return DataOutput<LoginThroughApiCommandOutput?>.New.WithData(new()
        {
            Token = data.Token,
            ExpiresAt = data.ExpiresAt,
            EmailVerified = data.EmailVerified,
            RequiresTwoFactor = data.RequiresTwoFactor,
            ChallengeToken = data.ChallengeToken,
            AvailableMethods = data.AvailableMethods
        }).WithMessage(HeimdallAuthMessages.AuthenticatedSuccessfully);
    }

    // An outcome this helper does not know must not become a 500: every route-specific outcome
    // (Closed, PasswordRequired, InvitationRequired) is mapped by its own handler before the helper is
    // called, so anything else that reaches the default arm is answered as an unavailable identity service.
    // RateLimited and Conflict are known outcomes on every route and are relayed as Heimdall gave them.
    internal static DataOutput<T?> Failure<T>(
        IHeimdallAuthResult result, string rejected, string? notFound = null)
        where T : class => result.Outcome switch
        {
            HeimdallAuthOutcome.InvalidRequest => DataOutput<T?>.New.WithError(rejected),
            HeimdallAuthOutcome.Rejected => DataOutput<T?>.New.WithError(rejected),
            HeimdallAuthOutcome.Unavailable => DataOutput<T?>.New.WithError(
                HeimdallAuthMessages.ServiceUnavailable),
            HeimdallAuthOutcome.NotFound => DataOutput<T?>.New.WithError(notFound ?? rejected),
            HeimdallAuthOutcome.RateLimited => RelayedRateLimit<T>(result),
            HeimdallAuthOutcome.Conflict => RelayedConflict<T>(result),
            _ => DataOutput<T?>.New.WithError(HeimdallAuthMessages.ServiceUnavailable)
        };

    // For a route whose caller sends nothing Heimdall could refuse once Fortuna has validated it (a mode lookup, a
    // code check, which Heimdall answers valid: false whatever the code): any refusal but the rate limit means
    // Fortuna, or a proxy in front of Heimdall, is misconfigured, so it is answered as an unavailable identity
    // service and Heimdall's text is not passed on. The rate limit is the caller's own and is relayed.
    internal static DataOutput<T?> UnavailableUnlessRateLimited<T>(IHeimdallAuthResult result)
        where T : class => result.Outcome == HeimdallAuthOutcome.RateLimited
        ? RelayedRateLimit<T>(result)
        : DataOutput<T?>.New.WithError(HeimdallAuthMessages.ServiceUnavailable);

    // Heimdall's rate limit, with Heimdall's own message, or Fortuna's when Heimdall named none (a proxy in front
    // of it can answer 429 itself); the outcome and the wait travel with it for the controller. Each relayed
    // outcome has a builder of its own, which sets it as a constant: scripts/error_responses.py reads from it which
    // statuses a route relays, so a route that relays only the rate limit does not document a conflict.
    internal static DataOutput<T?> RelayedRateLimit<T>(IHeimdallAuthResult result)
        where T : class => new HeimdallRelayedRefusal<T?>
        {
            Outcome = HeimdallAuthOutcome.RateLimited,
            RetryAfterSeconds = result.RetryAfterSeconds
        }.WithError(result.Message ?? HeimdallAuthMessages.TooManyAttempts);

    // Heimdall's conflict, with Heimdall's own message, or Fortuna's when Heimdall named none; it carries no wait.
    private static DataOutput<T?> RelayedConflict<T>(IHeimdallAuthResult result)
        where T : class => new HeimdallRelayedRefusal<T?>
        {
            Outcome = HeimdallAuthOutcome.Conflict
        }.WithError(result.Message ?? HeimdallAuthMessages.IdentityConflict);
}

/// <summary>
///     What the two sign-up routes, password registration and Google sign-in, answer of an invitation (UC-82),
///     apart from every other route: only they send a code, and only they can be asked for one.
/// </summary>
internal static class InvitationAnswers
{
    /// <summary>
    ///     The answer to an invitation outcome, or null for one every route shares. An invite-only scope asks for
    ///     a code; a code Heimdall refused is answered with Heimdall's message, its one answer whatever the cause.
    ///     Without a code, a refused request keeps the route's own answer.
    /// </summary>
    internal static DataOutput<T?>? Refusal<T>(IHeimdallAuthResult result, string? invitationCode)
        where T : class => result.Outcome switch
        {
            HeimdallAuthOutcome.InvitationRequired => DataOutput<T?>.New.WithError(
                HeimdallAuthMessages.RegistrationByInvitationOnly),
            HeimdallAuthOutcome.InvalidRequest when invitationCode is not null => DataOutput<T?>.New.WithError(
                result.Message ?? HeimdallAuthMessages.InvitationCodeInvalid),
            _ => null
        };
}

public sealed class GoogleSignInThroughApiCommandHandler(
    IHeimdallAuthGateway gateway,
    HeimdallAuthOptions options)
    : ICommandHandlerAsync<GoogleSignInThroughApiCommand, GoogleSignInThroughApiCommandOutput>
{
    public async Task<DataOutput<GoogleSignInThroughApiCommandOutput?>> HandleAsync(
        GoogleSignInThroughApiCommand command,
        CancellationToken cancellationToken = default)
    {
        // Heimdall decides whether the code matters: a sign-up may need it, and a Google user who already has an
        // account signs in as without one, the code ignored. Either sign-in is answered alike.
        var invitationCode = InvitationCodes.Normalized(command.InvitationCode);
        var result = await gateway.GoogleSignInAsync(
            command.IdToken, options.ScopeId, invitationCode, cancellationToken);
        if (result.Outcome != HeimdallAuthOutcome.Succeeded)
        {
            return InvitationAnswers.Refusal<GoogleSignInThroughApiCommandOutput>(
                    result, invitationCode) ??
                LoginThroughApiCommandHandler.Failure<GoogleSignInThroughApiCommandOutput>(
                    result, HeimdallAuthMessages.AuthenticationRejected);
        }

        return DataOutput<GoogleSignInThroughApiCommandOutput?>.New.WithData(new()
        {
            Token = result.Data!.Token,
            ExpiresAt = result.Data.ExpiresAt,
            EmailVerified = result.Data.EmailVerified
        }).WithMessage(HeimdallAuthMessages.AuthenticatedSuccessfully);
    }
}

public sealed class VerifyTwoFactorThroughApiCommandHandler(
    IHeimdallAuthGateway gateway)
    : ICommandHandlerAsync<VerifyTwoFactorThroughApiCommand, VerifyTwoFactorThroughApiCommandOutput>
{
    public async Task<DataOutput<VerifyTwoFactorThroughApiCommandOutput?>> HandleAsync(
        VerifyTwoFactorThroughApiCommand command,
        CancellationToken cancellationToken = default)
    {
        var result = await gateway.VerifyTwoFactorAsync(
            command.ChallengeToken, command.Code, command.RecoveryCode, cancellationToken);
        if (result.Outcome != HeimdallAuthOutcome.Succeeded)
        {
            return LoginThroughApiCommandHandler.Failure<VerifyTwoFactorThroughApiCommandOutput>(
                result, HeimdallAuthMessages.TwoFactorRejected);
        }

        return DataOutput<VerifyTwoFactorThroughApiCommandOutput?>.New.WithData(new()
        {
            Token = result.Data!.Token,
            ExpiresAt = result.Data.ExpiresAt,
            EmailVerified = result.Data.EmailVerified
        }).WithMessage(HeimdallAuthMessages.AuthenticatedSuccessfully);
    }
}

public sealed class GoogleSignOutThroughApiCommandHandler(IHeimdallAuthGateway gateway)
    : ICommandHandlerAsync<GoogleSignOutThroughApiCommand, GoogleSignOutThroughApiCommandOutput>
{
    public async Task<DataOutput<GoogleSignOutThroughApiCommandOutput?>> HandleAsync(
        GoogleSignOutThroughApiCommand command,
        CancellationToken cancellationToken = default)
    {
        var result = await gateway.GoogleSignOutAsync(command.BearerToken, cancellationToken);

        return result.Outcome == HeimdallAuthOutcome.Succeeded
            ? DataOutput<GoogleSignOutThroughApiCommandOutput?>.New
                .WithData(new GoogleSignOutThroughApiCommandOutput())
                .WithMessage(HeimdallAuthMessages.SignedOutSuccessfully)
            : LoginThroughApiCommandHandler.Failure<GoogleSignOutThroughApiCommandOutput>(
                result, HeimdallAuthMessages.AuthenticationRejected);
    }
}

public sealed class RequestPasswordRecoveryThroughApiCommandHandler(
    IHeimdallAuthGateway gateway,
    HeimdallAuthOptions options)
    : ICommandHandlerAsync<RequestPasswordRecoveryThroughApiCommand,
        RequestPasswordRecoveryThroughApiCommandOutput>
{
    public async Task<DataOutput<RequestPasswordRecoveryThroughApiCommandOutput?>> HandleAsync(
        RequestPasswordRecoveryThroughApiCommand command,
        CancellationToken cancellationToken = default)
    {
        var result = await gateway.RequestPasswordRecoveryAsync(
            command.Email.Trim(), options.ScopeId, cancellationToken);

        return result.Outcome == HeimdallAuthOutcome.Succeeded
            ? DataOutput<RequestPasswordRecoveryThroughApiCommandOutput?>.New
                .WithData(new RequestPasswordRecoveryThroughApiCommandOutput())
                .WithMessage(HeimdallAuthMessages.PasswordRecoveryRequested)
            : LoginThroughApiCommandHandler.Failure<RequestPasswordRecoveryThroughApiCommandOutput>(
                result, HeimdallAuthMessages.RequestRejected);
    }
}

/// <summary>
///     Forwards a registration to Heimdall with the configured scope (UC-81). Heimdall answers a free
///     and a taken address alike, and so does this: the only answers that differ are a closed scope,
///     a malformed request and an unreachable Heimdall, none of which says anything about an address.
///     With an invitation code (UC-82) the caller has shown they hold what was mailed to the address:
///     Heimdall creates the account at once, which is answered "sign in now" rather than "check your
///     email", and an address already held is named by Heimdall's conflict.
/// </summary>
public sealed class RegisterThroughApiCommandHandler(
    IHeimdallAuthGateway gateway,
    HeimdallAuthOptions options)
    : ICommandHandlerAsync<RegisterThroughApiCommand, RegisterThroughApiCommandOutput>
{
    public async Task<DataOutput<RegisterThroughApiCommandOutput?>> HandleAsync(
        RegisterThroughApiCommand command,
        CancellationToken cancellationToken = default)
    {
        var invitationCode = InvitationCodes.Normalized(command.InvitationCode);
        var result = await gateway.RegisterAsync(
            command.Name.Trim(), command.Email.Trim(), command.Password, options.ScopeId, invitationCode,
            cancellationToken);

        return result.Outcome switch
        {
            // The message carries the difference, and the controller's status with it (201 or 202); the
            // output stays empty, so no person identifier ever reaches the client.
            HeimdallAuthOutcome.Succeeded => DataOutput<RegisterThroughApiCommandOutput?>.New
                .WithData(new RegisterThroughApiCommandOutput())
                .WithMessage(result.Data?.AccountCreated == true
                    ? HeimdallAuthMessages.AccountCreated
                    : HeimdallAuthMessages.RegistrationRequested),
            HeimdallAuthOutcome.Closed => DataOutput<RegisterThroughApiCommandOutput?>.New
                .WithError(HeimdallAuthMessages.RegistrationUnavailable),
            _ => InvitationAnswers.Refusal<RegisterThroughApiCommandOutput>(
                    result, invitationCode) ??
                LoginThroughApiCommandHandler.Failure<RegisterThroughApiCommandOutput>(
                    result, HeimdallAuthMessages.RequestRejected)
        };
    }
}

/// <summary>
///     Asks Heimdall whether a code would be accepted for Fortuna's scope now (UC-82 AF-02). The scope is always the
///     configured one, whatever the caller sends. Heimdall answers <c>valid: false</c> alike for every cause and names
///     no address; this passes on only that answer and the code's expiry. Since Heimdall refuses no code, a refusal
///     of one Fortuna validated is Fortuna's misconfiguration, answered as an unavailable identity service; only
///     Heimdall's rate limit is relayed.
/// </summary>
public sealed class CheckInvitationCodeThroughApiCommandHandler(
    IHeimdallAuthGateway gateway,
    HeimdallAuthOptions options)
    : ICommandHandlerAsync<CheckInvitationCodeThroughApiCommand, CheckInvitationCodeThroughApiCommandOutput>
{
    public async Task<DataOutput<CheckInvitationCodeThroughApiCommandOutput?>> HandleAsync(
        CheckInvitationCodeThroughApiCommand command,
        CancellationToken cancellationToken = default)
    {
        // The validator has refused a missing, blank or overlong code; the gateway sends it normalised.
        var result = await gateway.CheckInvitationCodeAsync(command.Code, options.ScopeId, cancellationToken);
        if (result.Outcome != HeimdallAuthOutcome.Succeeded)
        {
            return LoginThroughApiCommandHandler
                .UnavailableUnlessRateLimited<CheckInvitationCodeThroughApiCommandOutput>(result);
        }

        return DataOutput<CheckInvitationCodeThroughApiCommandOutput?>.New.WithData(new()
        {
            Valid = result.Data!.Valid,
            ExpiresAt = result.Data.ExpiresAt
        }).WithMessage(HeimdallAuthMessages.InvitationCodeChecked);
    }
}

/// <summary>
///     Looks up the registration mode of Fortuna's configured scope (UC-82 AF-03); the caller names none. The caller
///     sends nothing to refuse, so anything that keeps Heimdall from naming the mode, a conflict included, is answered
///     as an unavailable identity service; only Heimdall's rate limit is relayed.
/// </summary>
public sealed class GetRegistrationModeThroughApiCommandHandler(
    IHeimdallAuthGateway gateway,
    HeimdallAuthOptions options)
    : ICommandHandlerAsync<GetRegistrationModeThroughApiCommand, GetRegistrationModeThroughApiCommandOutput>
{
    public async Task<DataOutput<GetRegistrationModeThroughApiCommandOutput?>> HandleAsync(
        GetRegistrationModeThroughApiCommand command,
        CancellationToken cancellationToken = default)
    {
        var result = await gateway.GetRegistrationModeAsync(options.ScopeId, cancellationToken);
        if (result.Outcome != HeimdallAuthOutcome.Succeeded)
        {
            return LoginThroughApiCommandHandler
                .UnavailableUnlessRateLimited<GetRegistrationModeThroughApiCommandOutput>(result);
        }

        return DataOutput<GetRegistrationModeThroughApiCommandOutput?>.New.WithData(new()
        {
            Mode = result.Data!.Mode
        }).WithMessage(HeimdallAuthMessages.RegistrationModeReturned);
    }
}

/// <summary>
///     Forwards a challenge-token-authorized resend to Heimdall (UC-77). Answers the same way on
///     every path Heimdall can take — a valid challenge, an unknown one, a forged one, an expired
///     one, one naming a person with no email method, and one whose reissues are spent — because a
///     response that varied would tell an anonymous caller whether an address is registered and has
///     email two-factor enabled. Only Heimdall being unreachable or rate-limiting the caller's address
///     is reported differently, and neither says anything about any account.
/// </summary>
public sealed class ResendTwoFactorChallengeCodeThroughApiCommandHandler(
    IHeimdallAuthGateway gateway)
    : ICommandHandlerAsync<ResendTwoFactorChallengeCodeThroughApiCommand,
        ResendTwoFactorChallengeCodeThroughApiCommandOutput>
{
    public async Task<DataOutput<ResendTwoFactorChallengeCodeThroughApiCommandOutput?>> HandleAsync(
        ResendTwoFactorChallengeCodeThroughApiCommand command,
        CancellationToken cancellationToken = default)
    {
        var result = await gateway.ResendTwoFactorChallengeCodeAsync(
            command.ChallengeToken, cancellationToken);

        // Every Heimdall outcome but unavailability and the rate limit collapses to the one
        // answer, a conflict included: a rejection distinguishable from a success is the oracle
        // this endpoint must not be. Heimdall rate-limits this route by the caller's address, not
        // by an account, so its refusal says nothing about any address and is relayed as it is.
        return result.Outcome switch
        {
            HeimdallAuthOutcome.Unavailable => DataOutput<ResendTwoFactorChallengeCodeThroughApiCommandOutput?>
                .New.WithError(HeimdallAuthMessages.ServiceUnavailable),
            HeimdallAuthOutcome.RateLimited => LoginThroughApiCommandHandler
                .RelayedRateLimit<ResendTwoFactorChallengeCodeThroughApiCommandOutput>(result),
            _ => DataOutput<ResendTwoFactorChallengeCodeThroughApiCommandOutput?>.New
                .WithData(new ResendTwoFactorChallengeCodeThroughApiCommandOutput())
                .WithMessage(HeimdallAuthMessages.ChallengeCodeResent)
        };
    }
}

public sealed class ResetPasswordThroughApiCommandHandler(
    IHeimdallAuthGateway gateway)
    : ICommandHandlerAsync<ResetPasswordThroughApiCommand, ResetPasswordThroughApiCommandOutput>
{
    public async Task<DataOutput<ResetPasswordThroughApiCommandOutput?>> HandleAsync(
        ResetPasswordThroughApiCommand command,
        CancellationToken cancellationToken = default)
    {
        var result = await gateway.ResetPasswordAsync(
            command.Token, command.NewPassword, cancellationToken);

        return result.Outcome == HeimdallAuthOutcome.Succeeded
            ? DataOutput<ResetPasswordThroughApiCommandOutput?>.New
                .WithData(new ResetPasswordThroughApiCommandOutput())
                .WithMessage(HeimdallAuthMessages.PasswordReset)
            : LoginThroughApiCommandHandler.Failure<ResetPasswordThroughApiCommandOutput>(
                result, HeimdallAuthMessages.RequestRejected);
    }
}

public sealed class VerifyEmailThroughApiCommandHandler(
    IHeimdallAuthGateway gateway)
    : ICommandHandlerAsync<VerifyEmailThroughApiCommand, VerifyEmailThroughApiCommandOutput>
{
    public async Task<DataOutput<VerifyEmailThroughApiCommandOutput?>> HandleAsync(
        VerifyEmailThroughApiCommand command,
        CancellationToken cancellationToken = default)
    {
        var result = await gateway.VerifyEmailAsync(command.Token, command.Password, cancellationToken);

        return result.Outcome switch
        {
            HeimdallAuthOutcome.Succeeded => DataOutput<VerifyEmailThroughApiCommandOutput?>.New
                .WithData(new VerifyEmailThroughApiCommandOutput())
                .WithMessage(HeimdallAuthMessages.EmailVerified),
            HeimdallAuthOutcome.PasswordRequired => DataOutput<VerifyEmailThroughApiCommandOutput?>.New
                .WithError(HeimdallAuthMessages.ConfirmationPasswordRequired),
            // Heimdall's verify-email answers 401 only for a wrong sign-up password.
            HeimdallAuthOutcome.Rejected => DataOutput<VerifyEmailThroughApiCommandOutput?>.New
                .WithError(HeimdallAuthMessages.ConfirmationPasswordIncorrect),
            _ => LoginThroughApiCommandHandler.Failure<VerifyEmailThroughApiCommandOutput>(
                result, HeimdallAuthMessages.RequestRejected)
        };
    }
}

public sealed class ResendVerificationThroughApiCommandHandler(IHeimdallAuthGateway gateway)
    : ICommandHandlerAsync<ResendVerificationThroughApiCommand,
        ResendVerificationThroughApiCommandOutput>
{
    public async Task<DataOutput<ResendVerificationThroughApiCommandOutput?>> HandleAsync(
        ResendVerificationThroughApiCommand command,
        CancellationToken cancellationToken = default)
    {
        var result = await gateway.ResendVerificationAsync(
            command.BearerToken, cancellationToken);

        return result.Outcome == HeimdallAuthOutcome.Succeeded
            ? DataOutput<ResendVerificationThroughApiCommandOutput?>.New
                .WithData(new ResendVerificationThroughApiCommandOutput())
                .WithMessage(HeimdallAuthMessages.VerificationResent)
            : LoginThroughApiCommandHandler.Failure<ResendVerificationThroughApiCommandOutput>(
                result, HeimdallAuthMessages.RequestRejected);
    }
}

public sealed class GetTwoFactorStatusThroughApiCommandHandler(IHeimdallAuthGateway gateway)
    : ICommandHandlerAsync<GetTwoFactorStatusThroughApiCommand,
        GetTwoFactorStatusThroughApiCommandOutput>
{
    public async Task<DataOutput<GetTwoFactorStatusThroughApiCommandOutput?>> HandleAsync(
        GetTwoFactorStatusThroughApiCommand command,
        CancellationToken cancellationToken = default)
    {
        var result = await gateway.GetTwoFactorStatusAsync(command.BearerToken, cancellationToken);
        if (result.Outcome != HeimdallAuthOutcome.Succeeded)
        {
            return LoginThroughApiCommandHandler.Failure<GetTwoFactorStatusThroughApiCommandOutput>(
                result, HeimdallAuthMessages.RequestRejected,
                HeimdallAuthMessages.TwoFactorNotFound);
        }

        return DataOutput<GetTwoFactorStatusThroughApiCommandOutput?>.New.WithData(new()
        {
            IsActive = result.Data!.IsActive,
            AppEnabled = result.Data.AppEnabled,
            EmailEnabled = result.Data.EmailEnabled,
            RemainingRecoveryCodes = result.Data.RemainingRecoveryCodes
        }).WithMessage(HeimdallAuthMessages.TwoFactorStatusReturned);
    }
}

public sealed class EnableTwoFactorThroughApiCommandHandler(
    IHeimdallAuthGateway gateway)
    : ICommandHandlerAsync<EnableTwoFactorThroughApiCommand, EnableTwoFactorThroughApiCommandOutput>
{
    public async Task<DataOutput<EnableTwoFactorThroughApiCommandOutput?>> HandleAsync(
        EnableTwoFactorThroughApiCommand command,
        CancellationToken cancellationToken = default)
    {
        var result = await gateway.EnableTwoFactorAsync(
            command.Methods, command.BearerToken, cancellationToken);
        if (result.Outcome != HeimdallAuthOutcome.Succeeded)
        {
            return LoginThroughApiCommandHandler.Failure<EnableTwoFactorThroughApiCommandOutput>(
                result, HeimdallAuthMessages.RequestRejected);
        }

        return DataOutput<EnableTwoFactorThroughApiCommandOutput?>.New.WithData(new()
        {
            OtpAuthUri = result.Data!.OtpAuthUri,
            EmailCodeSent = result.Data.EmailCodeSent
        }).WithMessage(HeimdallAuthMessages.TwoFactorSetupStarted);
    }
}

public sealed class ConfirmTwoFactorThroughApiCommandHandler(
    IHeimdallAuthGateway gateway)
    : ICommandHandlerAsync<ConfirmTwoFactorThroughApiCommand, ConfirmTwoFactorThroughApiCommandOutput>
{
    public async Task<DataOutput<ConfirmTwoFactorThroughApiCommandOutput?>> HandleAsync(
        ConfirmTwoFactorThroughApiCommand command,
        CancellationToken cancellationToken = default)
    {
        var result = await gateway.ConfirmTwoFactorAsync(
            command.AppCode, command.EmailCode, command.BearerToken, cancellationToken);
        if (result.Outcome != HeimdallAuthOutcome.Succeeded)
        {
            return LoginThroughApiCommandHandler.Failure<ConfirmTwoFactorThroughApiCommandOutput>(
                result, HeimdallAuthMessages.TwoFactorRejected,
                HeimdallAuthMessages.TwoFactorNotFound);
        }

        return DataOutput<ConfirmTwoFactorThroughApiCommandOutput?>.New.WithData(new()
        {
            Enabled = result.Data!.Enabled ?? true,
            RecoveryCodes = result.Data.RecoveryCodes
        }).WithMessage(HeimdallAuthMessages.TwoFactorEnabled);
    }
}

public sealed class DisableTwoFactorThroughApiCommandHandler(
    IHeimdallAuthGateway gateway)
    : ICommandHandlerAsync<DisableTwoFactorThroughApiCommand, DisableTwoFactorThroughApiCommandOutput>
{
    public async Task<DataOutput<DisableTwoFactorThroughApiCommandOutput?>> HandleAsync(
        DisableTwoFactorThroughApiCommand command,
        CancellationToken cancellationToken = default)
    {
        var result = await gateway.DisableTwoFactorAsync(
            command.Password, command.Code, command.RecoveryCode, command.BearerToken,
            cancellationToken);
        if (result.Outcome != HeimdallAuthOutcome.Succeeded)
        {
            return LoginThroughApiCommandHandler.Failure<DisableTwoFactorThroughApiCommandOutput>(
                result, HeimdallAuthMessages.TwoFactorRejected,
                HeimdallAuthMessages.TwoFactorNotFound);
        }

        return DataOutput<DisableTwoFactorThroughApiCommandOutput?>.New.WithData(new()
        {
            Disabled = result.Data!.Disabled
        }).WithMessage(HeimdallAuthMessages.TwoFactorDisabled);
    }
}

public sealed class RegenerateRecoveryCodesThroughApiCommandHandler(
    IHeimdallAuthGateway gateway)
    : ICommandHandlerAsync<RegenerateRecoveryCodesThroughApiCommand,
        RegenerateRecoveryCodesThroughApiCommandOutput>
{
    public async Task<DataOutput<RegenerateRecoveryCodesThroughApiCommandOutput?>> HandleAsync(
        RegenerateRecoveryCodesThroughApiCommand command,
        CancellationToken cancellationToken = default)
    {
        var result = await gateway.RegenerateRecoveryCodesAsync(
            command.Code, command.RecoveryCode, command.BearerToken, cancellationToken);
        if (result.Outcome != HeimdallAuthOutcome.Succeeded)
        {
            return LoginThroughApiCommandHandler.Failure<RegenerateRecoveryCodesThroughApiCommandOutput>(
                result, HeimdallAuthMessages.TwoFactorRejected,
                HeimdallAuthMessages.TwoFactorNotFound);
        }

        return DataOutput<RegenerateRecoveryCodesThroughApiCommandOutput?>.New.WithData(new()
        {
            RecoveryCodes = result.Data!.RecoveryCodes
        }).WithMessage(HeimdallAuthMessages.RecoveryCodesRegenerated);
    }
}
