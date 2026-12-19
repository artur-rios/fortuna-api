using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using ArturRios.Fortuna.Domain.Security;
using ArturRios.Fortuna.Shared.Security;
using ArturRios.Fortuna.Shared.Users;
using ArturRios.Fortuna.WebApi.Configuration;
using ArturRios.Fortuna.WebApi.Security;
using ArturRios.Jwt;
using ArturRios.Util.Test.Attributes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace ArturRios.Fortuna.WebApi.Tests;

public sealed class AuthenticationTests
{
    private const string Issuer = "heimdall-tests";
    private const string Audience = "fortuna-tests";

    [UnitTheory]
    [InlineData("FORTUNA_HEIMDALL_BASE_URL")]
    [InlineData("FORTUNA_HEIMDALL_SCOPE_ID")]
    public void GivenHeimdallSettingMissing_WhenConfigurationLoads_ThenStartupIsRejected(string key)
    {
        var values = ValidSettings();
        values.Remove(key);

        var exception = Assert.Throws<FortunaConfigurationException>(
            () => FortunaOptions.From(values.GetValueOrDefault));

        Assert.Contains(key, exception.Message, StringComparison.Ordinal);
    }

    [UnitTheory]
    [InlineData("FORTUNA_HEIMDALL_BASE_URL", "not-a-url")]
    [InlineData("FORTUNA_HEIMDALL_SCOPE_ID", "not-a-guid")]
    [InlineData("FORTUNA_HEIMDALL_SCOPE_ID", "00000000-0000-0000-0000-000000000000")]
    public void GivenHeimdallSettingInvalid_WhenConfigurationLoads_ThenStartupIsRejected(
        string key,
        string value)
    {
        var values = ValidSettings();
        values[key] = value;

        var exception = Assert.Throws<FortunaConfigurationException>(
            () => FortunaOptions.From(values.GetValueOrDefault));

        Assert.Contains(key, exception.Message, StringComparison.Ordinal);
    }

    [UnitFact]
    public void GivenHeimdallClaims_WhenClaimsAreMapped_ThenSubjectRoleScopeAndPermissionsArePreserved()
    {
        var identity = new FortunaIdentity(
            Guid.NewGuid(),
            (int)HeimdallRoles.User,
            TestHeimdallKeySet.ScopeId,
            ["fortuna.read", "fortuna.write"])
        {
            DisplayName = "Ada Lovelace"
        };
        var mapper = new FortunaIdentityMapper(LocalIdentityRule.From(JwksTestSupport.Options()));

        var restored = mapper.FromClaims(mapper.ToClaims(identity));

        var restoredIdentity = Assert.IsType<FortunaIdentity>(restored);
        Assert.Equal(identity.SubjectId, restoredIdentity.SubjectId);
        Assert.Equal(identity.RoleId, restoredIdentity.RoleId);
        Assert.Equal(identity.ScopeId, restoredIdentity.ScopeId);
        Assert.Equal(identity.Permissions, restoredIdentity.Permissions);
        Assert.Equal(identity.DisplayName, restoredIdentity.DisplayName);
    }

    [UnitTheory]
    [InlineData("not-a-guid", "3")]
    [InlineData("00000000-0000-0000-0000-000000000001", "99")]
    public void GivenUnusableIdentityClaims_WhenClaimsAreMapped_ThenIdentityIsRejected(
        string subject, string role)
    {
        var claims = new Dictionary<string, string>
        {
            [FortunaIdentityMapper.SubjectClaim] = subject,
            [FortunaIdentityMapper.RoleClaim] = role
        };

        Assert.Null(new FortunaIdentityMapper(LocalIdentityRule.From(JwksTestSupport.Options())).FromClaims(claims));
    }

    [UnitTheory]
    [InlineData(HeimdallRoles.SystemAdmin, FinancialRecordAccessResult.Forbidden)]
    [InlineData(HeimdallRoles.ScopeAdmin, FinancialRecordAccessResult.NotFound)]
    [InlineData(HeimdallRoles.User, FinancialRecordAccessResult.NotFound)]
    public void GivenCallerDoesNotOwnFinancialRecord_WhenAccessIsChecked_ThenNoDataIsDisclosed(
        HeimdallRoles role, FinancialRecordAccessResult expected)
    {
        var result = FinancialRecordAccess.Authorize(
            Guid.NewGuid(), (int)role, Guid.NewGuid());

        Assert.Equal(expected, result);
    }

    [UnitFact]
    public void GivenAccountOwnerOwnsFinancialRecord_WhenAccessIsChecked_ThenAccessIsAllowed()
    {
        var subject = Guid.NewGuid();

        var result = FinancialRecordAccess.Authorize(
            subject, (int)HeimdallRoles.User, subject);

        Assert.Equal(FinancialRecordAccessResult.Allowed, result);
    }

    [FunctionalFact]
    public async Task GivenNoToken_WhenProtectedEndpointIsRequested_ThenUnauthorizedIsReturned()
    {
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/__tests/authentication/actor", CancellationToken.None);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenMalformedToken_WhenProtectedEndpointIsRequested_ThenUnauthorizedHidesReason()
    {
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();
        Authorize(client, "not-a-jwt");

        var response = await client.GetAsync("/__tests/authentication/actor", CancellationToken.None);
        var body = await response.Content.ReadAsStringAsync(CancellationToken.None);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.DoesNotContain("signature", body, StringComparison.OrdinalIgnoreCase);
    }

    [FunctionalTheory]
    [InlineData(false, Issuer, Audience, 3600)]
    [InlineData(true, "wrong-issuer", Audience, 3600)]
    [InlineData(true, Issuer, "wrong-audience", 3600)]
    [InlineData(true, Issuer, Audience, -60)]
    public async Task GivenUntrustedToken_WhenProtectedEndpointIsRequested_ThenUnauthorizedIsReturned(
        bool signedByHeimdall, string issuer, string audience, double lifetimeSeconds)
    {
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();
        var key = signedByHeimdall ? TestHeimdallKeySet.Key : JwksTestSupport.NewKey();
        Authorize(client, TokenFor(Guid.NewGuid(), HeimdallRoles.User, key, issuer, audience, lifetimeSeconds));

        var response = await client.GetAsync("/__tests/authentication/actor", CancellationToken.None);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenValidHeimdallToken_WhenProtectedEndpointIsRequested_ThenActorClaimsAreAvailable()
    {
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();
        var subject = Guid.NewGuid();
        var scope = TestHeimdallKeySet.ScopeId;
        Authorize(client, TokenFor(subject, HeimdallRoles.User, scopeId: scope,
            permissions: ["fortuna.read", "fortuna.write"]));

        var actor = await client.GetFromJsonAsync<ActorProbe>(
            "/__tests/authentication/actor", CancellationToken.None);

        Assert.NotNull(actor);
        Assert.Equal(subject, actor.SubjectId);
        Assert.Equal((int)HeimdallRoles.User, actor.RoleId);
        Assert.Equal(scope, actor.ScopeId);
        Assert.Equal(["fortuna.read", "fortuna.write"], actor.Permissions);
    }

    [FunctionalFact]
    public async Task GivenAUserTokenForAnotherScope_WhenProtectedEndpointIsRequested_ThenUnauthorizedIsReturned()
    {
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();
        Authorize(client, TokenFor(Guid.NewGuid(), HeimdallRoles.User, scopeId: Guid.NewGuid()));

        var response = await client.GetAsync("/__tests/authentication/actor", CancellationToken.None);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenAUserTokenWithoutAScope_WhenProtectedEndpointIsRequested_ThenUnauthorizedIsReturned()
    {
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();
        Authorize(client, TokenFor(Guid.NewGuid(), HeimdallRoles.User, withoutScope: true));

        var response = await client.GetAsync("/__tests/authentication/actor", CancellationToken.None);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [FunctionalTheory]
    [InlineData(true, HttpStatusCode.OK)]
    [InlineData(false, HttpStatusCode.Unauthorized)]
    public async Task GivenAScopeAdminToken_WhenProtectedEndpointIsRequested_ThenOnlyAnOwnerOfFortunasScopeIsAdmitted(
        bool ownsFortunasScope, HttpStatusCode expected)
    {
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();
        Guid[] owned = ownsFortunasScope ? [Guid.NewGuid(), TestHeimdallKeySet.ScopeId] : [Guid.NewGuid()];
        Authorize(client, TokenFor(Guid.NewGuid(), HeimdallRoles.ScopeAdmin, ownedScopeIds: owned));

        var response = await client.GetAsync("/__tests/authentication/actor", CancellationToken.None);

        Assert.Equal(expected, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenASystemAdminTokenWithoutAScope_WhenProtectedEndpointIsRequested_ThenTheActorIsAdmitted()
    {
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();
        Authorize(client, TokenFor(Guid.NewGuid(), HeimdallRoles.SystemAdmin));

        var response = await client.GetAsync("/__tests/authentication/actor", CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenALocalAccountToken_WhenProtectedEndpointIsRequested_ThenNoScopeIsRequired()
    {
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();
        var issued = factory.Services.GetRequiredService<ILocalAuthTokenIssuer>().Issue(Guid.NewGuid(), "Local User");
        Authorize(client, issued.Token);

        var response = await client.GetAsync("/__tests/authentication/actor", CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>
    /// fortuna-ui reads the <c>fortuna_local</c> claim, so a local sign-in still writes it: only a Heimdall
    /// token may no longer make its holder local by carrying it.
    /// </summary>
    [FunctionalFact]
    public async Task GivenALocalSignIn_WhenTheTokenIsIssued_ThenItStillCarriesTheFortunaLocalClaim()
    {
        await using var factory = CreateFactory();

        var issued = factory.Services.GetRequiredService<ILocalAuthTokenIssuer>().Issue(Guid.NewGuid(), "Local User");
        var token = new JsonWebToken(issued.Token);

        Assert.Equal(FortunaOptions.DefaultLocalTokenIssuer, token.Issuer);
        Assert.True(token.TryGetPayloadValue<string>(FortunaIdentityMapper.LocalIdentityClaim, out var local));
        Assert.Equal(bool.TrueString, local);
    }

    [FunctionalFact]
    public async Task GivenAnotherUsersRecord_WhenRequested_ThenNotFoundIsIndistinguishableFromMissing()
    {
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();
        Authorize(client, TokenFor(Guid.NewGuid(), HeimdallRoles.User));

        var other = await client.GetAsync(
            $"/__tests/authentication/records/{Guid.NewGuid()}", CancellationToken.None);
        var missing = await client.GetAsync(
            $"/__tests/authentication/missing/{Guid.NewGuid()}", CancellationToken.None);

        Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
        Assert.Equal(missing.StatusCode, other.StatusCode);
        var otherProblem = await other.Content.ReadFromJsonAsync<ProblemDetails>();
        var missingProblem = await missing.Content.ReadFromJsonAsync<ProblemDetails>();
        Assert.Equal(missingProblem!.Status, otherProblem!.Status);
        Assert.Equal(missingProblem.Title, otherProblem.Title);
        Assert.Equal(missingProblem.Type, otherProblem.Type);
    }

    [FunctionalFact]
    public async Task GivenInstanceAdministrator_WhenFinancialRecordIsRequested_ThenForbiddenIsReturned()
    {
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();
        var subject = Guid.NewGuid();
        Authorize(client, TokenFor(subject, HeimdallRoles.SystemAdmin));

        var response = await client.GetAsync(
            $"/__tests/authentication/records/{subject}", CancellationToken.None);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    private static WebApplicationFactory<Program> CreateFactory()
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
                services.RemoveAll<IUserProfileProvisioner>();
                services.AddSingleton<IUserProfileProvisioner, StubUserProfileProvisioner>();
                services.AddControllers().AddApplicationPart(typeof(AuthenticationProbeController).Assembly);
            });
        });
    }

    private static void Authorize(HttpClient client, string token) =>
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

    private static string TokenFor(
        Guid subject,
        HeimdallRoles role,
        JwtKey? key = null,
        string issuer = Issuer,
        string audience = Audience,
        double lifetimeSeconds = 3600,
        Guid? scopeId = null,
        IReadOnlyCollection<string>? permissions = null,
        bool withoutScope = false,
        IReadOnlyCollection<Guid>? ownedScopeIds = null)
    {
        // Heimdall names a User's scope in every token it issues them: by default, Fortuna's.
        var scope = withoutScope ? null : scopeId ?? (role == HeimdallRoles.User ? TestHeimdallKeySet.ScopeId : null);
        var identity = new FortunaIdentity(subject, (int)role, scope, permissions ?? [])
        {
            DisplayName = "Test User"
        };
        var tokenClaims = new FortunaIdentityMapper().ToClaims(identity);

        if (ownedScopeIds is not null)
        {
            tokenClaims[HeimdallScopeRule.OwnedScopesClaim] = string.Join(",", ownedScopeIds);
        }

        if (lifetimeSeconds < 0)
        {
            var now = DateTime.UtcNow;
            var claims = tokenClaims.Select(claim => new Claim(claim.Key, claim.Value));
            var descriptor = new SecurityTokenDescriptor
            {
                Subject = new ClaimsIdentity(claims),
                Issuer = issuer,
                Audience = audience,
                NotBefore = now.AddMinutes(-2),
                IssuedAt = now.AddMinutes(-2),
                Expires = now.AddMinutes(-1),
                SigningCredentials = new SigningCredentials(
                    (key ?? TestHeimdallKeySet.Key).ToSecurityKey(),
                    SecurityAlgorithms.EcdsaSha256)
            };

            return new JwtSecurityTokenHandler().WriteToken(
                new JwtSecurityTokenHandler().CreateToken(descriptor));
        }

        var configuration = new JwtConfiguration(
            lifetimeSeconds,
            issuer,
            audience,
            string.Empty,
            tokenClaims);

        return key is null
            ? TestHeimdallKeySet.Sign(configuration)
            : new JwtHandler().CreateToken(configuration with
            {
                Algorithm = JwtAlgorithms.ES256,
                Keys = [key],
                SigningKeyId = key.Id
            });
    }

    private static Dictionary<string, string?> ValidSettings() => new()
    {
        ["FORTUNA_DATA_CONNECTIONSTRING"] = TestDatabase.Unreachable,
        ["FORTUNA_DATA_DATABASETYPE"] = "PostgreSql",
        ["FORTUNA_STORAGE_PROVIDER"] = "Filesystem",
        ["FORTUNA_STORAGE_PATH"] = Path.Combine(Path.GetTempPath(), "fortuna-api-tests"),
        ["FORTUNA_LOG_DIRECTORY"] = Path.Combine(Path.GetTempPath(), "fortuna-api-test-logs"),
        ["FORTUNA_JOB_QUEUE_CAPACITY"] = "32",
        ["FORTUNA_AUTH_TOKEN_ISSUER"] = Issuer,
        ["FORTUNA_AUTH_TOKEN_AUDIENCE"] = Audience,
        ["FORTUNA_AUTH_TOKEN_EXPIRATION_IN_SECONDS"] = "3600",
        ["FORTUNA_DEFAULT_DISPLAY_CURRENCY"] = "BRL",
        ["FORTUNA_LOCALE"] = "pt-BR",
        ["FORTUNA_LOCAL_AUTH_ENABLED"] = "false",
        ["FORTUNA_LOCAL_AUTH_RECOVERY_CODE_COUNT"] = "10"
        ,
        ["FORTUNA_HEIMDALL_BASE_URL"] = "https://heimdall.example.test"
        ,
        ["FORTUNA_HEIMDALL_JWKS_URL"] = TestHeimdallKeySet.Url,
        ["FORTUNA_LOCAL_TOKEN_SECRET"] = "fortuna-tests-local-token-secret-with-enough-entropy",
        ["FORTUNA_HEIMDALL_SCOPE_ID"] = TestHeimdallKeySet.ScopeIdText
    };

    private sealed class StubUserProfileProvisioner : IUserProfileProvisioner
    {
        public Task<UserProfileSnapshot> GetOrCreateAsync(
            Guid externalSubject,
            string displayName,
            CancellationToken cancellationToken)
        {
            var now = DateTimeOffset.UtcNow;

            return Task.FromResult(new UserProfileSnapshot(
                Guid.NewGuid(),
                externalSubject,
                displayName,
                "BRL",
                false,
                now,
                now));
        }
    

        public Task RecordEmailAsync(Guid subject, string email, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<bool> HasEmailAsync(Guid subject, CancellationToken cancellationToken) => Task.FromResult(false);
    }

    public sealed record ActorProbe(
        Guid SubjectId,
        int RoleId,
        Guid? ScopeId,
        IReadOnlyCollection<string> Permissions);
}

[ApiController]
[Route("__tests/authentication")]
public sealed class AuthenticationProbeController(IRequestActorAccessor actorAccessor) : ControllerBase
{
    [HttpGet("actor")]
    public ActionResult<AuthenticationTests.ActorProbe> Actor()
    {
        var actor = actorAccessor.Actor!;

        return Ok(new AuthenticationTests.ActorProbe(
            actor.SubjectId, actor.RoleId, actor.ScopeId, actor.Permissions));
    }

    [HttpGet("records/{ownerId:guid}")]
    public IActionResult Record(Guid ownerId)
    {
        var actor = actorAccessor.Actor!;

        return FinancialRecordAccess.Authorize(actor.SubjectId, actor.RoleId, ownerId) switch
        {
            FinancialRecordAccessResult.Allowed => Ok(),
            FinancialRecordAccessResult.Forbidden => Forbid(),
            _ => NotFound()
        };
    }

    [HttpGet("missing/{id:guid}")]
    public IActionResult Missing(Guid id) => NotFound();
}
