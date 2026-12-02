using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ArturRios.Fortuna.Shared.Security;
using Microsoft.Extensions.Logging;

namespace ArturRios.Fortuna.Integration.Security;

public sealed class HeimdallAuthGateway(
    HttpClient httpClient,
    ILogger<HeimdallAuthGateway>? logger = null) : IHeimdallAuthGateway
{
    // The registration modes by the names Heimdall spells them with (UC-82 AF-03), the only answers its mode lookup
    // may give. Matched ordinally on the whole name, unlike Enum.TryParse, which also takes numbers, flag lists,
    // padding and, if asked, another case.
    private static readonly Dictionary<string, RegistrationMode> RegistrationModes =
        Enum.GetValues<RegistrationMode>().ToDictionary(mode => mode.ToString(), StringComparer.Ordinal);

    private static readonly JsonSerializerOptions ErrorJsonOptions = new(JsonSerializerDefaults.Web);

    public Task<HeimdallAuthResult<HeimdallLoginResult>> LoginAsync(
        string email, string password, Guid scopeId, CancellationToken cancellationToken) =>
        SendAsync<object, HeimdallLoginResult>(HttpMethod.Post,
            "api/auth/login", new { email, password, scopeId }, null, cancellationToken);

    // The code is sent normalised (InvitationCodes), so left out of the body when there is none or it is blank, and
    // a Heimdall that predates invitations is sent what it always was.
    public Task<HeimdallAuthResult<HeimdallGoogleSignInResult>> GoogleSignInAsync(
        string idToken, Guid scopeId, string? invitationCode, CancellationToken cancellationToken) =>
        SendAsync<object, HeimdallGoogleSignInResult>(HttpMethod.Post,
            "api/auth/google",
            InvitationCodes.Normalized(invitationCode) is { } code
                ? new { idToken, scopeId, invitationCode = code }
                : new { idToken, scopeId },
            null, cancellationToken,
            relaysInvitationRefusals: true);

    public Task<HeimdallAuthResult<HeimdallTwoFactorVerificationResult>> VerifyTwoFactorAsync(
        string challengeToken, string? code, string? recoveryCode, CancellationToken cancellationToken) =>
        SendAsync<object, HeimdallTwoFactorVerificationResult>(HttpMethod.Post,
            "api/auth/2fa/verify", new { challengeToken, code, recoveryCode }, null, cancellationToken);

    public Task<HeimdallAuthResult<object>> ResendTwoFactorChallengeCodeAsync(
        string challengeToken, CancellationToken cancellationToken) =>
        SendAsync<object, object>(HttpMethod.Post,
            "api/auth/2fa/challenge/resend", new { challengeToken }, null, cancellationToken);

    public Task<HeimdallAuthResult<object>> GoogleSignOutAsync(
        string bearerToken, CancellationToken cancellationToken) =>
        SendAsync<object, object>(HttpMethod.Post,
            "api/auth/google/sign-out", new { }, bearerToken, cancellationToken);

    public Task<HeimdallAuthResult<object>> RequestPasswordRecoveryAsync(
        string email, Guid scopeId, CancellationToken cancellationToken) =>
        SendAsync<object, object>(HttpMethod.Post,
            "api/auth/password-recovery", new { email, scopeId }, null, cancellationToken);

    // Heimdall answers 201 when a code created the account at once and 202 when it awaits its emailed
    // confirmation; only that difference is kept, never the person identifier a 201 carries.
    public Task<HeimdallAuthResult<HeimdallRegistrationResult>> RegisterAsync(
        string name, string email, string password, Guid scopeId, string? invitationCode,
        CancellationToken cancellationToken) =>
        ExchangeAsync<object, object, HeimdallRegistrationResult>(HttpMethod.Post,
            "api/auth/register",
            InvitationCodes.Normalized(invitationCode) is { } code
                ? new { name, email, password, scopeId, invitationCode = code }
                : new { name, email, password, scopeId },
            null, cancellationToken,
            (status, _) => new HeimdallRegistrationResult(status == HttpStatusCode.Created),
            forbidden: HeimdallAuthOutcome.Closed,
            relaysInvitationRefusals: true);

    // By POST, as Heimdall takes it, so that the code stays out of every access log on the way. The code is sent as
    // every invitation code is; a missing one is Heimdall's to refuse, not an exception: callers validate first, and
    // the gateway must not fail on their behalf.
    public Task<HeimdallAuthResult<HeimdallInvitationCheckResult>> CheckInvitationCodeAsync(
        string code, Guid scopeId, CancellationToken cancellationToken) =>
        SendAsync<object, HeimdallInvitationCheckResult>(HttpMethod.Post,
            "api/auth/invitations/check", new { code = InvitationCodes.Normalized(code), scopeId }, null,
            cancellationToken);

    // A missing mode is no answer, and neither is one Fortuna does not know: Fortuna promises its clients one of
    // the four modes, so anything else is reported unavailable rather than passed on as a mode.
    public Task<HeimdallAuthResult<HeimdallRegistrationModeResult>> GetRegistrationModeAsync(
        Guid scopeId, CancellationToken cancellationToken) =>
        ExchangeAsync<object, RegistrationModeAnswer, HeimdallRegistrationModeResult>(HttpMethod.Get,
            $"api/auth/registration-mode?scopeId={scopeId}", null, null, cancellationToken,
            (_, data) => data.Mode is { } name && RegistrationModes.TryGetValue(name, out var mode)
                ? new HeimdallRegistrationModeResult(mode)
                : null);

    public Task<HeimdallAuthResult<object>> ResetPasswordAsync(
        string token, string newPassword, CancellationToken cancellationToken) =>
        SendAsync<object, object>(HttpMethod.Post,
            "api/auth/password-reset", new { token, newPassword }, null, cancellationToken);

    public Task<HeimdallAuthResult<object>> VerifyEmailAsync(
        string token, string? password, CancellationToken cancellationToken) =>
        SendAsync<object, object>(HttpMethod.Post,
            "api/auth/verify-email", new { token, password }, null, cancellationToken,
            forbidden: HeimdallAuthOutcome.Unavailable,
            unprocessable: HeimdallAuthOutcome.PasswordRequired);

    public Task<HeimdallAuthResult<object>> ResendVerificationAsync(
        string bearerToken, CancellationToken cancellationToken) =>
        SendAsync<object, object>(HttpMethod.Post,
            "api/auth/resend-verification", new { }, bearerToken, cancellationToken);

    public Task<HeimdallAuthResult<HeimdallTwoFactorStatusResult>> GetTwoFactorStatusAsync(
        string bearerToken, CancellationToken cancellationToken) =>
        SendAsync<object, HeimdallTwoFactorStatusResult>(HttpMethod.Get,
            "api/auth/2fa", null, bearerToken, cancellationToken);

    public Task<HeimdallAuthResult<HeimdallTwoFactorSetupResult>> EnableTwoFactorAsync(
        IReadOnlyCollection<string> methods, string bearerToken, CancellationToken cancellationToken) =>
        SendAsync<object, HeimdallTwoFactorSetupResult>(HttpMethod.Post,
            "api/auth/2fa/enable", new { methods }, bearerToken, cancellationToken);

    public Task<HeimdallAuthResult<HeimdallRecoveryCodesResult>> ConfirmTwoFactorAsync(
        string? appCode, string? emailCode, string bearerToken, CancellationToken cancellationToken) =>
        SendAsync<object, HeimdallRecoveryCodesResult>(HttpMethod.Post,
            "api/auth/2fa/confirm", new { appCode, emailCode }, bearerToken, cancellationToken);

    public Task<HeimdallAuthResult<HeimdallTwoFactorDisabledResult>> DisableTwoFactorAsync(
        string password, string? code, string? recoveryCode, string bearerToken,
        CancellationToken cancellationToken) =>
        SendAsync<object, HeimdallTwoFactorDisabledResult>(HttpMethod.Post,
            "api/auth/2fa/disable", new { password, code, recoveryCode }, bearerToken, cancellationToken);

    public Task<HeimdallAuthResult<HeimdallRecoveryCodesResult>> RegenerateRecoveryCodesAsync(
        string? code, string? recoveryCode, string bearerToken, CancellationToken cancellationToken) =>
        SendAsync<object, HeimdallRecoveryCodesResult>(HttpMethod.Post,
            "api/auth/2fa/recovery-codes/regenerate", new { code, recoveryCode }, bearerToken,
            cancellationToken);

    private Task<HeimdallAuthResult<TResponse>> SendAsync<TRequest, TResponse>(
        HttpMethod method,
        string path,
        TRequest? payload,
        string? bearerToken,
        CancellationToken cancellationToken,
        HeimdallAuthOutcome forbidden = HeimdallAuthOutcome.Rejected,
        HeimdallAuthOutcome unprocessable = HeimdallAuthOutcome.Unavailable,
        bool relaysInvitationRefusals = false)
        where TResponse : class =>
        ExchangeAsync<TRequest, TResponse, TResponse>(method, path, payload, bearerToken, cancellationToken,
            static (_, data) => data, forbidden, unprocessable, relaysInvitationRefusals);

    // Sends one request and maps Heimdall's answer. A success's data is read as TWire and handed, with its
    // status, to project; data that is missing, or that project turns down (null), is Unavailable.
    // relaysInvitationRefusals marks the sign-up routes (UC-82), where a 403 can ask for a code and a 400's
    // message can be Heimdall's answer to one.
    private async Task<HeimdallAuthResult<TResponse>> ExchangeAsync<TRequest, TWire, TResponse>(
        HttpMethod method,
        string path,
        TRequest? payload,
        string? bearerToken,
        CancellationToken cancellationToken,
        Func<HttpStatusCode, TWire, TResponse?> project,
        HeimdallAuthOutcome forbidden = HeimdallAuthOutcome.Rejected,
        HeimdallAuthOutcome unprocessable = HeimdallAuthOutcome.Unavailable,
        bool relaysInvitationRefusals = false)
        where TWire : class
        where TResponse : class
    {
        try
        {
            using var request = new HttpRequestMessage(method, path);
            if (payload is not null)
            {
                request.Content = JsonContent.Create(payload);
            }
            if (!string.IsNullOrWhiteSpace(bearerToken))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
            }

            using var response = await httpClient.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                var envelope = await response.Content.ReadFromJsonAsync<HeimdallEnvelope<TWire>>(
                    cancellationToken);
                var data = envelope?.Data is null ? null : project(response.StatusCode, envelope.Data);
                if (data is null)
                {
                    logger?.LogWarning(
                        "Heimdall request to {Path} returned a successful response without usable data.",
                        path);

                    return new(HeimdallAuthOutcome.Unavailable);
                }

                return new(HeimdallAuthOutcome.Succeeded, data);
            }

            logger?.LogWarning(
                "Heimdall request to {Path} failed with status {StatusCode}.",
                path,
                (int)response.StatusCode);

            // Heimdall's 429 and 409 are answers for the caller, not failures to hide: their message is
            // passed on, and a 429's Retry-After with it. Every other refusal keeps its upstream text out.
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                return new(HeimdallAuthOutcome.RateLimited)
                {
                    Message = await ErrorMessageAsync(response, cancellationToken),
                    RetryAfterSeconds = RetryAfterSeconds(response)
                };
            }
            if (response.StatusCode == HttpStatusCode.Conflict)
            {
                return new(HeimdallAuthOutcome.Conflict)
                {
                    Message = await ErrorMessageAsync(response, cancellationToken)
                };
            }

            // On the sign-up routes Heimdall's 400 can be its answer to the code ("This invitation code is not
            // valid."), which the caller relays, and only its invite-only 403 asks the client for a code: matched
            // exactly, so every other 403 keeps its route's meaning (a closed scope on registration, a refusal on
            // Google sign-in).
            if (relaysInvitationRefusals && response.StatusCode == HttpStatusCode.BadRequest)
            {
                return new(HeimdallAuthOutcome.InvalidRequest)
                {
                    Message = await ErrorMessageAsync(response, cancellationToken)
                };
            }
            if (relaysInvitationRefusals && response.StatusCode == HttpStatusCode.Forbidden &&
                string.Equals(await ErrorMessageAsync(response, cancellationToken),
                    HeimdallAnswers.RegistrationByInvitationOnly, StringComparison.Ordinal))
            {
                return new(HeimdallAuthOutcome.InvitationRequired);
            }

            return response.StatusCode switch
            {
                HttpStatusCode.BadRequest => new(HeimdallAuthOutcome.InvalidRequest),
                HttpStatusCode.NotFound => new(HeimdallAuthOutcome.NotFound),
                HttpStatusCode.Unauthorized => new(HeimdallAuthOutcome.Rejected),
                // A refusal on most routes; on registration, a scope that is closed to it (UC-81).
                // Verify-email passes Unavailable: Heimdall never answers it 403, so one comes from
                // something in front of Heimdall and must not read as a wrong sign-up password.
                HttpStatusCode.Forbidden => new(forbidden),
                // Mapped per route; verify-email passes PasswordRequired, every other route Unavailable.
                HttpStatusCode.UnprocessableEntity => new(unprocessable),
                _ => new(HeimdallAuthOutcome.Unavailable)
            };
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or
            JsonException or NotSupportedException)
        {
            // A refusal by the plain-HTTP guard is a configuration problem, not Heimdall being down, so
            // it is named. Only the fixed refusal is logged: the handler's own message adds the address.
            if (IsPrivateNetworkRefusal(exception))
            {
                logger?.LogWarning(
                    "Heimdall request to {Path} was refused by the private-network guard: {Refusal}",
                    path,
                    PrivateNetworkConnector.RefusedMessage);
            }
            else
            {
                logger?.LogWarning(
                    "Heimdall request to {Path} could not be completed ({FailureType}).",
                    path,
                    exception.GetType().Name);
            }

            return new(HeimdallAuthOutcome.Unavailable);
        }
    }

    // The first error of Heimdall's envelope, or null when the body is not one (a proxy in front of
    // Heimdall can answer 429 itself, in plain text). Reading it never turns the refusal into another:
    // a body in a charset .NET does not know (InvalidOperationException) counts as no message too.
    private static async Task<string?> ErrorMessageAsync(
        HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            var envelope = JsonSerializer.Deserialize<HeimdallErrorEnvelope>(body, ErrorJsonOptions);

            return envelope?.Errors?.FirstOrDefault(error => !string.IsNullOrWhiteSpace(error))?.Trim();
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or
            NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    // SocketsHttpHandler wraps what its connect callback throws, so the refusal may be the inner exception.
    private static bool IsPrivateNetworkRefusal(Exception exception) =>
        exception.Message.Contains(PrivateNetworkConnector.RefusedMessage, StringComparison.Ordinal) ||
        exception.InnerException?.Message.Contains(PrivateNetworkConnector.RefusedMessage,
            StringComparison.Ordinal) == true;

    // Only the delta-seconds form is relayed; an HTTP date, or anything that does not parse, is dropped.
    private static int? RetryAfterSeconds(HttpResponseMessage response) =>
        response.Headers.RetryAfter?.Delta is { } delta && delta >= TimeSpan.Zero &&
        delta.TotalSeconds <= int.MaxValue
            ? (int)delta.TotalSeconds
            : null;

    private sealed class HeimdallEnvelope<T>
    {
        public T? Data { get; init; }
    }

    private sealed class HeimdallErrorEnvelope
    {
        public IReadOnlyList<string?>? Errors { get; init; }
    }

    // The mode as Heimdall writes it, read as text so that a name Fortuna does not know is no answer, not a failure.
    private sealed class RegistrationModeAnswer
    {
        public string? Mode { get; init; }
    }
}
