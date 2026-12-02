using System.Text.Json.Serialization;
using ArturRios.Mediator.Command;

namespace ArturRios.Fortuna.Command.Input;

public sealed class LoginThroughApiCommand : BaseCommand
{
    public string Email { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
}

public sealed class GoogleSignInThroughApiCommand : BaseCommand
{
    public string IdToken { get; set; } = string.Empty;

    /// <summary>
    ///     Optional: the invitation code mailed to the Google account's address (UC-82 AF-01). Heimdall asks for it
    ///     only of a sign-up; a Google user who already has an account signs in without it, and one given then is
    ///     ignored. Sent trimmed, a blank one as none; never logged, echoed or stored.
    /// </summary>
    public string? InvitationCode { get; set; }
}

public sealed class VerifyTwoFactorThroughApiCommand : BaseCommand
{
    public string ChallengeToken { get; set; } = string.Empty;
    public string? Code { get; set; }
    public string? RecoveryCode { get; set; }
}

/// <summary>
///     Intent to have Heimdall reissue the email code for a two-factor challenge that is still
///     outstanding (UC-77), so a caller who never received the first one can ask for another
///     without restarting sign-in. Carries only the challenge token — the address the code goes to
///     is resolved by Heimdall from the token itself and is never the caller's to choose.
/// </summary>
public sealed class ResendTwoFactorChallengeCodeThroughApiCommand : BaseCommand
{
    public string ChallengeToken { get; set; } = string.Empty;
}

public sealed class GoogleSignOutThroughApiCommand : BaseCommand
{
    [JsonIgnore]
    public string BearerToken { get; set; } = string.Empty;
}

public sealed class RequestPasswordRecoveryThroughApiCommand : BaseCommand
{
    public string Email { get; set; } = string.Empty;
}

/// <summary>
///     Intent to register a connected identity through Fortuna (UC-81), or with an invitation code to create it at
///     once (UC-82). Fortuna attaches its configured Heimdall scope; the caller never names one.
/// </summary>
public sealed class RegisterThroughApiCommand : BaseCommand
{
    public string Name { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;

    /// <summary>
    ///     Optional: the invitation code mailed to <see cref="Email" />, typed or taken from the emailed link
    ///     (UC-82). With a valid one Heimdall creates the account at once. Sent trimmed, a blank one as none;
    ///     never logged, echoed or stored.
    /// </summary>
    public string? InvitationCode { get; set; }
}

/// <summary>
///     Intent to learn whether an invitation code would be accepted for Fortuna's scope now (UC-82 AF-02), so a
///     sign-up page can say so before the form is sent. Fortuna attaches its configured Heimdall scope; the caller
///     never names one.
/// </summary>
public sealed class CheckInvitationCodeThroughApiCommand : BaseCommand
{
    /// <summary>The code to check. Sent trimmed; never logged, echoed or stored.</summary>
    public string Code { get; set; } = string.Empty;
}

/// <summary>
///     Intent to learn the registration mode of Fortuna's configured Heimdall scope (UC-82 AF-03), so a sign-up page
///     knows whether to ask for an invitation code. It names no scope: Fortuna's is the only one it can ask about.
/// </summary>
public sealed class GetRegistrationModeThroughApiCommand : BaseCommand;

public sealed class ResetPasswordThroughApiCommand : BaseCommand
{
    public string Token { get; set; } = string.Empty;
    public string NewPassword { get; set; } = string.Empty;
}

public sealed class VerifyEmailThroughApiCommand : BaseCommand
{
    public string Token { get; set; } = string.Empty;

    /// <summary>
    ///     The password chosen at sign-up. Read only for a sign-up confirmation link; a plain
    ///     email-verification token ignores it.
    /// </summary>
    public string? Password { get; set; }
}

public abstract class AuthenticatedHeimdallCommand : BaseCommand
{
    [JsonIgnore]
    public string BearerToken { get; set; } = string.Empty;
}

public sealed class ResendVerificationThroughApiCommand : AuthenticatedHeimdallCommand;

public sealed class GetTwoFactorStatusThroughApiCommand : AuthenticatedHeimdallCommand;

public sealed class EnableTwoFactorThroughApiCommand : AuthenticatedHeimdallCommand
{
    public List<string> Methods { get; set; } = [];
}

public sealed class ConfirmTwoFactorThroughApiCommand : AuthenticatedHeimdallCommand
{
    public string? AppCode { get; set; }
    public string? EmailCode { get; set; }
}

public sealed class DisableTwoFactorThroughApiCommand : AuthenticatedHeimdallCommand
{
    public string Password { get; set; } = string.Empty;
    public string? Code { get; set; }
    public string? RecoveryCode { get; set; }
}

public sealed class RegenerateRecoveryCodesThroughApiCommand : AuthenticatedHeimdallCommand
{
    public string? Code { get; set; }
    public string? RecoveryCode { get; set; }
}
