using ArturRios.Fortuna.Shared.Messages;
using ArturRios.Fortuna.WebApi.Configuration;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Fortuna.WebApi.Tests;

public sealed class FortunaOptionsForwardingTests
{
    [UnitTheory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData(null, false)]
    public void GivenTheCloudflareSetting_WhenParsed_ThenItSaysWhetherCloudflareIsInFront(string? value, bool expected)
    {
        var result = FortunaOptions.Parse(Settings(("FORTUNA_CLOUDFLARE_PROXIED", value)).GetValueOrDefault);

        Assert.True(result.IsValid, string.Join("; ", result.Errors));
        Assert.Equal(expected, result.Options.BehindCloudflare);
    }

    [UnitFact]
    public void GivenACloudflareSettingThatIsNotABoolean_WhenParsed_ThenItIsAnError()
    {
        var result = FortunaOptions.Parse(Settings(("FORTUNA_CLOUDFLARE_PROXIED", "yes")).GetValueOrDefault);

        Assert.Equal([ConfigurationMessages.Boolean("FORTUNA_CLOUDFLARE_PROXIED")], result.Errors);
    }

    internal static Dictionary<string, string?> Settings(params (string Key, string? Value)[] extra)
    {
        var settings = new Dictionary<string, string?>
        {
            ["FORTUNA_DATA_CONNECTIONSTRING"] = TestDatabase.Unreachable,
            ["FORTUNA_DATA_DATABASETYPE"] = "PostgreSql",
            ["FORTUNA_STORAGE_PROVIDER"] = "Filesystem",
            ["FORTUNA_STORAGE_PATH"] = Path.Combine(Path.GetTempPath(), "fortuna-api-tests"),
            ["FORTUNA_LOG_DIRECTORY"] = Path.Combine(Path.GetTempPath(), "fortuna-api-test-logs"),
            ["FORTUNA_AUTH_TOKEN_ISSUER"] = "heimdall-tests",
            ["FORTUNA_AUTH_TOKEN_AUDIENCE"] = "fortuna-tests",
            ["FORTUNA_LOCALE"] = "pt-BR",
            ["FORTUNA_HEIMDALL_BASE_URL"] = "https://heimdall.example.test",
            ["FORTUNA_HEIMDALL_JWKS_URL"] = TestHeimdallKeySet.Url,
            ["FORTUNA_LOCAL_TOKEN_SECRET"] = "fortuna-tests-local-token-secret-with-enough-entropy",
            ["FORTUNA_HEIMDALL_SCOPE_ID"] = TestHeimdallKeySet.ScopeIdText
        };
        foreach (var (key, value) in extra)
        {
            settings[key] = value;
        }

        return settings;
    }
}
