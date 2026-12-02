using ArturRios.Fortuna.Shared.Security;
using ArturRios.Mediator.Command;

namespace ArturRios.Fortuna.Command.Output;

public sealed class LoginThroughApiCommandOutput : CommandOutput
{
    public string? Token { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public bool? EmailVerified { get; set; }
    public bool RequiresTwoFactor { get; set; }
    public string? ChallengeToken { get; set; }
    public IReadOnlyCollection<string>? AvailableMethods { get; set; }
}

public sealed class GoogleSignInThroughApiCommandOutput : CommandOutput
{
    public string Token { get; set; } = string.Empty;
    public DateTimeOffset ExpiresAt { get; set; }
    public bool EmailVerified { get; set; }
}

public sealed class VerifyTwoFactorThroughApiCommandOutput : CommandOutput
{
    public string Token { get; set; } = string.Empty;
    public DateTimeOffset ExpiresAt { get; set; }
    public bool EmailVerified { get; set; }
}

/// <summary>
///     Deliberately empty. Any field describing what happened — whether the challenge was real,
///     whether the person has the email method, whether a code went out — would answer the question
///     this operation exists to leave unanswered.
/// </summary>
public sealed class ResendTwoFactorChallengeCodeThroughApiCommandOutput : CommandOutput;

public sealed class GoogleSignOutThroughApiCommandOutput : CommandOutput;

public sealed class RequestPasswordRecoveryThroughApiCommandOutput : CommandOutput;

/// <summary>
///     Deliberately empty: any field describing what happened would say whether the address was
///     already registered (UC-81 AF-01). An account a code created (UC-82) is told by the message
///     and status alone; Heimdall's person identifier is never passed on.
/// </summary>
public sealed class RegisterThroughApiCommandOutput : CommandOutput;

/// <summary>
///     Heimdall's answer to a code check, and nothing more: never an address, nor why a code is not valid, which
///     Heimdall answers alike for every cause.
/// </summary>
public sealed class CheckInvitationCodeThroughApiCommandOutput : CommandOutput
{
    public bool Valid { get; set; }

    /// <summary>When a valid code stops being accepted, in UTC; <c>null</c> for a code that is not valid.</summary>
    public DateTime? ExpiresAt { get; set; }
}

/// <summary>
///     <see cref="Mode" /> by its name as Heimdall spells it: <c>Closed</c>, <c>InviteOnly</c>, <c>OpenWithInvites</c>
///     or <c>OpenWithoutInvites</c>. An enum rather than a string so that the OpenAPI document names the four, never
///     null, and a client generated from it gets a closed set.
/// </summary>
public sealed class GetRegistrationModeThroughApiCommandOutput : CommandOutput
{
    public RegistrationMode Mode { get; set; }
}

public sealed class ResetPasswordThroughApiCommandOutput : CommandOutput;

public sealed class VerifyEmailThroughApiCommandOutput : CommandOutput;

public sealed class ResendVerificationThroughApiCommandOutput : CommandOutput;

public sealed class GetTwoFactorStatusThroughApiCommandOutput : CommandOutput
{
    public bool IsActive { get; set; }
    public bool AppEnabled { get; set; }
    public bool EmailEnabled { get; set; }
    public int RemainingRecoveryCodes { get; set; }
}

public sealed class EnableTwoFactorThroughApiCommandOutput : CommandOutput
{
    public string? OtpAuthUri { get; set; }
    public bool? EmailCodeSent { get; set; }
}

public sealed class ConfirmTwoFactorThroughApiCommandOutput : CommandOutput
{
    public bool Enabled { get; set; }
    public IReadOnlyCollection<string> RecoveryCodes { get; set; } = [];
}

public sealed class DisableTwoFactorThroughApiCommandOutput : CommandOutput
{
    public bool Disabled { get; set; }
}

public sealed class RegenerateRecoveryCodesThroughApiCommandOutput : CommandOutput
{
    public IReadOnlyCollection<string> RecoveryCodes { get; set; } = [];
}
