using System.Security.Claims;
using ArturRios.Fortuna.Domain.Security;
using ArturRios.Fortuna.WebApi.Configuration;
using Microsoft.AspNetCore.Authentication.JwtBearer;

namespace ArturRios.Fortuna.WebApi.Security;

/// <summary>
/// FR-ID-56: a token Heimdall issued is Fortuna's only when it is for Fortuna's scope
/// (<c>FORTUNA_HEIMDALL_SCOPE_ID</c>). Heimdall signs every scope's tokens with the same key, issuer and audience,
/// so those checks alone would admit the people of every scope it serves.
/// </summary>
/// <remarks>
/// A User is admitted when its <c>scopeId</c> is Fortuna's scope, a Scope Admin when its <c>ownedScopeIds</c>
/// include it, and a System Admin, Fortuna's instance administrator, always. Any other token from Heimdall fails
/// authentication, answered <c>401</c>. Fortuna's local-account tokens are not Heimdall's and are not checked here.
/// </remarks>
public static class HeimdallScopeRule
{
    /// <summary>The claim in which Heimdall lists, comma-separated, the scopes a Scope Admin owns.</summary>
    public const string OwnedScopesClaim = "ownedScopeIds";

    private const string LoggerName = "ArturRios.Fortuna.WebApi.Security.HeimdallScopeRule";

    /// <summary>Whether <paramref name="principal" />, from a Heimdall token, may act in <paramref name="fortunaScope" />.</summary>
    public static bool Admits(ClaimsPrincipal principal, Guid fortunaScope)
    {
        if (!int.TryParse(principal.FindFirst(FortunaIdentityMapper.RoleClaim)?.Value, out var roleId))
        {
            return false;
        }

        return roleId switch
        {
            (int)HeimdallRoles.SystemAdmin => true,
            (int)HeimdallRoles.ScopeAdmin => OwnedScopes(principal).Contains(fortunaScope),
            (int)HeimdallRoles.User => Guid.TryParse(
                                           principal.FindFirst(FortunaIdentityMapper.ScopeClaim)?.Value,
                                           out var scope) &&
                                       scope == fortunaScope,
            _ => false
        };
    }

    /// <summary>
    /// Fails the authentication of a Heimdall token that <see cref="Admits" /> refuses, and logs the scopes it named
    /// and Fortuna's, which are public identifiers, so a wrong <c>FORTUNA_HEIMDALL_SCOPE_ID</c> shows in the log.
    /// </summary>
    public static void OnTokenValidated(TokenValidatedContext context, FortunaOptions options)
    {
        if (context.Principal is not { } principal ||
            !string.Equals(context.SecurityToken?.Issuer, options.AuthTokenIssuer, StringComparison.Ordinal) ||
            Admits(principal, options.HeimdallScopeId))
        {
            return;
        }

        context.HttpContext.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(LoggerName).LogWarning(
            "Refused a Heimdall token for another scope: role {RoleId}, scope {TokenScope}, owned scopes " +
            "{OwnedScopes}; Fortuna's scope is {FortunaScope}",
            principal.FindFirst(FortunaIdentityMapper.RoleClaim)?.Value,
            principal.FindFirst(FortunaIdentityMapper.ScopeClaim)?.Value,
            principal.FindFirst(OwnedScopesClaim)?.Value,
            options.HeimdallScopeId);
        context.Fail("The token is not for Fortuna's scope.");
    }

    private static IEnumerable<Guid> OwnedScopes(ClaimsPrincipal principal) =>
        principal.FindAll(OwnedScopesClaim)
            .SelectMany(claim => claim.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(value => Guid.TryParse(value, out var scope) ? scope : Guid.Empty)
            .Where(scope => scope != Guid.Empty);
}
