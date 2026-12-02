using System.Globalization;
using ArturRios.Fortuna.Command.Input;
using ArturRios.Fortuna.Command.Output;
using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.Shared.Security;
using ArturRios.Output;
using ArturRios.Util.WebApi.AspNetCore;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace ArturRios.Fortuna.WebApi.Controllers;

[ApiController]
[Route("api/auth")]
public sealed class AuthController : FortunaController
{
    public const string AnonymousRateLimitPolicy = "AuthAnonymous";

    private static readonly IReadOnlyDictionary<string, int> Statuses =
        FortunaStatusMap.With(new Dictionary<string, int>
        {
            [HeimdallAuthMessages.AuthenticationRejected] = StatusCodes.Status401Unauthorized,
            [HeimdallAuthMessages.TwoFactorRejected] = StatusCodes.Status401Unauthorized,
            [HeimdallAuthMessages.TwoFactorNotFound] = StatusCodes.Status404NotFound,
            [HeimdallAuthMessages.ServiceUnavailable] = StatusCodes.Status503ServiceUnavailable,
            [HeimdallAuthMessages.TooManyAttempts] = StatusCodes.Status429TooManyRequests,
            [HeimdallAuthMessages.IdentityConflict] = StatusCodes.Status409Conflict,
            [HeimdallAuthMessages.RegistrationRequested] = StatusCodes.Status202Accepted,
            [HeimdallAuthMessages.AccountCreated] = StatusCodes.Status201Created,
            [HeimdallAuthMessages.RegistrationUnavailable] = StatusCodes.Status403Forbidden,
            [HeimdallAuthMessages.RegistrationByInvitationOnly] = StatusCodes.Status403Forbidden,
            [HeimdallAuthMessages.InvitationCodeInvalid] = StatusCodes.Status400BadRequest,
            [HeimdallAuthMessages.ConfirmationPasswordRequired] = StatusCodes.Status422UnprocessableEntity,
            [HeimdallAuthMessages.ConfirmationPasswordIncorrect] = StatusCodes.Status401Unauthorized
        });

    // Heimdall's own answers, relayed with Heimdall's message: the status comes from the outcome,
    // since the message is not one of Fortuna's.
    private static readonly IReadOnlyDictionary<HeimdallAuthOutcome, int> RelayedStatuses =
        new Dictionary<HeimdallAuthOutcome, int>
        {
            [HeimdallAuthOutcome.RateLimited] = StatusCodes.Status429TooManyRequests,
            [HeimdallAuthOutcome.Conflict] = StatusCodes.Status409Conflict
        };

    protected override IReadOnlyDictionary<string, int> StatusMap => Statuses;

    protected override ActionResult<DataOutput<T?>> Respond<T>(
        DataOutput<T?> result,
        IReadOnlyDictionary<string, int>? statusMap = null)
        where T : default
    {
        if (result is not IHeimdallRelayedRefusal relayed ||
            !RelayedStatuses.TryGetValue(relayed.Outcome, out var status))
        {
            return base.Respond(result, statusMap);
        }

        if (relayed.RetryAfterSeconds is { } seconds)
        {
            Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        }

        return result.ToActionResult(statusCode: status);
    }

    [HttpPost("login")]
    [AllowAnonymous]
    [EnableRateLimiting(AnonymousRateLimitPolicy)]
    public async Task<ActionResult<DataOutput<LoginThroughApiCommandOutput?>>> Login(
        [FromBody] LoginThroughApiCommand command)
    {
        return await SendAsync<
            LoginThroughApiCommand, LoginThroughApiCommandOutput>(command);
    }

    [HttpPost("google")]
    [AllowAnonymous]
    [EnableRateLimiting(AnonymousRateLimitPolicy)]
    public async Task<ActionResult<DataOutput<GoogleSignInThroughApiCommandOutput?>>> Google(
        [FromBody] GoogleSignInThroughApiCommand command)
    {
        return await SendAsync<
            GoogleSignInThroughApiCommand, GoogleSignInThroughApiCommandOutput>(command);
    }

    [HttpPost("2fa/verify")]
    [AllowAnonymous]
    [EnableRateLimiting(AnonymousRateLimitPolicy)]
    public async Task<ActionResult<DataOutput<VerifyTwoFactorThroughApiCommandOutput?>>> VerifyTwoFactor(
        [FromBody] VerifyTwoFactorThroughApiCommand command)
    {
        return await SendAsync<
            VerifyTwoFactorThroughApiCommand, VerifyTwoFactorThroughApiCommandOutput>(command);
    }

    [HttpPost("2fa/challenge/resend")]
    [AllowAnonymous]
    [EnableRateLimiting(AnonymousRateLimitPolicy)]
    public async Task<ActionResult<DataOutput<ResendTwoFactorChallengeCodeThroughApiCommandOutput?>>>
        ResendTwoFactorChallengeCode(
            [FromBody] ResendTwoFactorChallengeCodeThroughApiCommand command)
    {
        return await SendAsync<
            ResendTwoFactorChallengeCodeThroughApiCommand,
            ResendTwoFactorChallengeCodeThroughApiCommandOutput>(command);
    }

    [HttpPost("google/sign-out")]
    public async Task<ActionResult<DataOutput<GoogleSignOutThroughApiCommandOutput?>>> GoogleSignOut()
    {
        var command = new GoogleSignOutThroughApiCommand
        {
            BearerToken = BearerToken()
        };

        return await SendAsync<
            GoogleSignOutThroughApiCommand, GoogleSignOutThroughApiCommandOutput>(command);
    }

    [HttpPost("password-recovery")]
    [AllowAnonymous]
    [EnableRateLimiting(AnonymousRateLimitPolicy)]
    public async Task<ActionResult<DataOutput<RequestPasswordRecoveryThroughApiCommandOutput?>>>
        RequestPasswordRecovery([FromBody] RequestPasswordRecoveryThroughApiCommand command)
    {
        return await SendAsync<
            RequestPasswordRecoveryThroughApiCommand,
            RequestPasswordRecoveryThroughApiCommandOutput>(command);
    }

    /// <summary>
    ///     Registers a connected identity in Fortuna's Heimdall scope (UC-81). Answers 202 alike for a
    ///     free and a taken address; Heimdall holds only a pending registration, and the account exists,
    ///     and can sign in, only after its holder follows the emailed link and confirms with the
    ///     password chosen at sign-up. With a valid invitation code (UC-82) Heimdall creates the account
    ///     at once and this answers 201: the holder can sign in now. Neither answer names the person.
    ///     The Fortuna profile is created on the first authenticated request.
    /// </summary>
    [HttpPost("register")]
    [AllowAnonymous]
    [EnableRateLimiting(AnonymousRateLimitPolicy)]
    [ProducesResponseType(typeof(DataOutput<RegisterThroughApiCommandOutput?>),
        StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(DataOutput<RegisterThroughApiCommandOutput?>),
        StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(DataOutput<RegisterThroughApiCommandOutput?>),
        StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(DataOutput<RegisterThroughApiCommandOutput?>),
        StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(DataOutput<RegisterThroughApiCommandOutput?>),
        StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(DataOutput<RegisterThroughApiCommandOutput?>),
        StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(typeof(DataOutput<RegisterThroughApiCommandOutput?>),
        StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<DataOutput<RegisterThroughApiCommandOutput?>>> Register(
        [FromBody] RegisterThroughApiCommand command)
    {
        return await SendAsync<RegisterThroughApiCommand, RegisterThroughApiCommandOutput>(command);
    }

    /// <summary>
    ///     Checks an invitation code against Fortuna's Heimdall scope (UC-82 AF-02): whether it would be accepted now,
    ///     and until when. Heimdall answers <c>valid: false</c> alike for every cause and names no address. The scope
    ///     is always Fortuna's; one the caller sends is ignored.
    /// </summary>
    [HttpPost("invitations/check")]
    [AllowAnonymous]
    [EnableRateLimiting(AnonymousRateLimitPolicy)]
    public async Task<ActionResult<DataOutput<CheckInvitationCodeThroughApiCommandOutput?>>> CheckInvitationCode(
        [FromBody] CheckInvitationCodeThroughApiCommand command)
    {
        return await SendAsync<
            CheckInvitationCodeThroughApiCommand, CheckInvitationCodeThroughApiCommandOutput>(command);
    }

    /// <summary>
    ///     Reports the registration mode of Fortuna's Heimdall scope (UC-82 AF-03): <c>Closed</c>, <c>InviteOnly</c>,
    ///     <c>OpenWithInvites</c> or <c>OpenWithoutInvites</c>, so a sign-up page knows whether to ask for a code.
    ///     The route takes no scope.
    /// </summary>
    [HttpGet("registration-mode")]
    [AllowAnonymous]
    [EnableRateLimiting(AnonymousRateLimitPolicy)]
    public async Task<ActionResult<DataOutput<GetRegistrationModeThroughApiCommandOutput?>>> GetRegistrationMode()
    {
        return await SendAsync<
            GetRegistrationModeThroughApiCommand, GetRegistrationModeThroughApiCommandOutput>(new());
    }

    [HttpPost("password-reset")]
    [AllowAnonymous]
    [EnableRateLimiting(AnonymousRateLimitPolicy)]
    public async Task<ActionResult<DataOutput<ResetPasswordThroughApiCommandOutput?>>> ResetPassword(
        [FromBody] ResetPasswordThroughApiCommand command)
    {
        return await SendAsync<
            ResetPasswordThroughApiCommand, ResetPasswordThroughApiCommandOutput>(command);
    }

    [HttpPost("verify-email")]
    [AllowAnonymous]
    [EnableRateLimiting(AnonymousRateLimitPolicy)]
    [ProducesResponseType(typeof(DataOutput<VerifyEmailThroughApiCommandOutput?>),
        StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(DataOutput<VerifyEmailThroughApiCommandOutput?>),
        StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(DataOutput<VerifyEmailThroughApiCommandOutput?>),
        StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(DataOutput<VerifyEmailThroughApiCommandOutput?>),
        StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(DataOutput<VerifyEmailThroughApiCommandOutput?>),
        StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(typeof(DataOutput<VerifyEmailThroughApiCommandOutput?>),
        StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(typeof(DataOutput<VerifyEmailThroughApiCommandOutput?>),
        StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<DataOutput<VerifyEmailThroughApiCommandOutput?>>> VerifyEmail(
        [FromBody] VerifyEmailThroughApiCommand command)
    {
        return await SendAsync<
            VerifyEmailThroughApiCommand, VerifyEmailThroughApiCommandOutput>(command);
    }

    [HttpPost("resend-verification")]
    public async Task<ActionResult<DataOutput<ResendVerificationThroughApiCommandOutput?>>>
        ResendVerification()
    {
        return await SendAsync<
            ResendVerificationThroughApiCommand, ResendVerificationThroughApiCommandOutput>(
                new() { BearerToken = BearerToken() });
    }

    [HttpGet("2fa")]
    public async Task<ActionResult<DataOutput<GetTwoFactorStatusThroughApiCommandOutput?>>>
        GetTwoFactorStatus()
    {
        return await SendAsync<
            GetTwoFactorStatusThroughApiCommand, GetTwoFactorStatusThroughApiCommandOutput>(
                new() { BearerToken = BearerToken() });
    }

    [HttpPost("2fa/enable")]
    public async Task<ActionResult<DataOutput<EnableTwoFactorThroughApiCommandOutput?>>> EnableTwoFactor(
        [FromBody] EnableTwoFactorThroughApiCommand command)
    {
        command.BearerToken = BearerToken();

        return await SendAsync<
            EnableTwoFactorThroughApiCommand, EnableTwoFactorThroughApiCommandOutput>(command);
    }

    [HttpPost("2fa/confirm")]
    public async Task<ActionResult<DataOutput<ConfirmTwoFactorThroughApiCommandOutput?>>> ConfirmTwoFactor(
        [FromBody] ConfirmTwoFactorThroughApiCommand command)
    {
        command.BearerToken = BearerToken();

        return await SendAsync<
            ConfirmTwoFactorThroughApiCommand, ConfirmTwoFactorThroughApiCommandOutput>(command);
    }

    [HttpPost("2fa/disable")]
    public async Task<ActionResult<DataOutput<DisableTwoFactorThroughApiCommandOutput?>>> DisableTwoFactor(
        [FromBody] DisableTwoFactorThroughApiCommand command)
    {
        command.BearerToken = BearerToken();

        return await SendAsync<
            DisableTwoFactorThroughApiCommand, DisableTwoFactorThroughApiCommandOutput>(command);
    }

    [HttpPost("2fa/recovery-codes/regenerate")]
    public async Task<ActionResult<DataOutput<RegenerateRecoveryCodesThroughApiCommandOutput?>>>
        RegenerateRecoveryCodes([FromBody] RegenerateRecoveryCodesThroughApiCommand command)
    {
        command.BearerToken = BearerToken();

        return await SendAsync<
            RegenerateRecoveryCodesThroughApiCommand,
            RegenerateRecoveryCodesThroughApiCommandOutput>(command);
    }

    private string BearerToken() =>
        Request.Headers.Authorization.ToString()["Bearer ".Length..];
}
