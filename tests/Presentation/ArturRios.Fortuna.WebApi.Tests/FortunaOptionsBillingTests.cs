using ArturRios.Fortuna.WebApi.Configuration;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Fortuna.WebApi.Tests;

public sealed class FortunaOptionsBillingTests
{
    [UnitFact]
    public void GivenNoPaymentSetting_WhenParsed_ThenPaymentsAreOffWithDefaults()
    {
        var result = FortunaOptions.Parse(Settings().GetValueOrDefault);

        Assert.True(result.IsValid, string.Join("; ", result.Errors));
        Assert.False(result.Options.Billing.PaymentsEnabled);
        Assert.Equal(30, result.Options.Billing.RetentionDays);
        Assert.Equal(7, result.Options.Billing.WarningDays);
        Assert.Null(result.Options.Billing.HermesBaseUri);
        Assert.Null(result.Options.Billing.HermesApiKey);
    }

    [UnitFact]
    public void GivenPaymentsOnWithoutHermes_WhenParsed_ThenBothHermesSettingsAreNamed()
    {
        var result = FortunaOptions.Parse(Settings(("FORTUNA_PAYMENTS_ENABLED", "true")).GetValueOrDefault);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, error => error.Contains("FORTUNA_HERMES_BASE_URL", StringComparison.Ordinal));
        Assert.Contains(result.Errors, error => error.Contains("FORTUNA_HERMES_API_KEY", StringComparison.Ordinal));
    }

    [UnitFact]
    public void GivenPaymentsOnWithHermes_WhenParsed_ThenTheHermesSettingsAreKept()
    {
        var result = FortunaOptions.Parse(Settings(
            ("FORTUNA_PAYMENTS_ENABLED", "true"),
            ("FORTUNA_HERMES_BASE_URL", "https://hermes.example.test"),
            ("FORTUNA_HERMES_API_KEY", "hermes-key")).GetValueOrDefault);

        Assert.True(result.IsValid, string.Join("; ", result.Errors));
        Assert.True(result.Options.Billing.PaymentsEnabled);
        Assert.Equal(new Uri("https://hermes.example.test/"), result.Options.Billing.HermesBaseUri);
        Assert.Equal("hermes-key", result.Options.Billing.HermesApiKey);
    }

    [UnitFact]
    public void GivenPaymentsOff_WhenHermesUnset_ThenValid()
    {
        var result = FortunaOptions.Parse(Settings(("FORTUNA_PAYMENTS_ENABLED", "false")).GetValueOrDefault);

        Assert.True(result.IsValid, string.Join("; ", result.Errors));
    }

    [UnitTheory]
    [InlineData("FORTUNA_SUBSCRIPTION_WARNING_DAYS", "30")]
    [InlineData("FORTUNA_SUBSCRIPTION_RETENTION_DAYS", "0")]
    [InlineData("FORTUNA_SUBSCRIPTION_RETENTION_DAYS", "366")]
    public void GivenPaymentsOff_WhenRetentionOrWarningOutOfRange_ThenStartsWithDefaults(string key, string days)
    {
        var result = FortunaOptions.Parse(Settings((key, days)).GetValueOrDefault);

        Assert.True(result.IsValid, string.Join("; ", result.Errors));
        Assert.Equal(30, result.Options.Billing.RetentionDays);
        Assert.Equal(7, result.Options.Billing.WarningDays);
    }

    [UnitTheory]
    [InlineData("0")]
    [InlineData("366")]
    public void GivenRetentionOutOfRange_WhenParsed_ThenRefused(string days)
    {
        var result = FortunaOptions.Parse(PaymentsOn(("FORTUNA_SUBSCRIPTION_RETENTION_DAYS", days)).GetValueOrDefault);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, error =>
            error.Contains("FORTUNA_SUBSCRIPTION_RETENTION_DAYS", StringComparison.Ordinal));
    }

    [UnitFact]
    public void GivenWarningNotBelowRetention_WhenParsed_ThenRefused()
    {
        var result = FortunaOptions.Parse(PaymentsOn(
            ("FORTUNA_SUBSCRIPTION_RETENTION_DAYS", "30"),
            ("FORTUNA_SUBSCRIPTION_WARNING_DAYS", "30")).GetValueOrDefault);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, error =>
            error.Contains("FORTUNA_SUBSCRIPTION_WARNING_DAYS", StringComparison.Ordinal));
    }

    private static Dictionary<string, string?> PaymentsOn(params (string Key, string Value)[] extra) =>
        Settings([
            ("FORTUNA_PAYMENTS_ENABLED", "true"),
            ("FORTUNA_HERMES_BASE_URL", "https://hermes.example.test"),
            ("FORTUNA_HERMES_API_KEY", "hermes-key"),
            .. extra
        ]);

    private static Dictionary<string, string?> Settings(params (string Key, string Value)[] extra)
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
