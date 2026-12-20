using ArturRios.Fortuna.WebApi.Configuration;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Fortuna.WebApi.Tests;

public sealed class FortunaOptionsSyncTests
{
    [UnitFact]
    public void GivenNoSyncSetting_WhenParsed_ThenOffWithDefaults()
    {
        var result = FortunaOptions.Parse(Settings().GetValueOrDefault);

        Assert.True(result.IsValid, string.Join("; ", result.Errors));
        Assert.False(result.Options.Sync.Enabled);
        Assert.Equal(180, result.Options.Sync.TombstoneDays);
        Assert.Equal(90, result.Options.Sync.ReceiptDays);
    }

    [UnitFact]
    public void GivenSyncOnWithSqlite_WhenParsed_ThenRefusedNamingBothSettings()
    {
        var result = FortunaOptions.Parse(Settings(
            ("FORTUNA_SYNC_ENABLED", "true"),
            ("FORTUNA_DATA_DATABASETYPE", "SQLite")).GetValueOrDefault);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, error =>
            error.Contains("FORTUNA_SYNC_ENABLED", StringComparison.Ordinal) &&
            error.Contains("FORTUNA_DATA_DATABASETYPE", StringComparison.Ordinal));
    }

    [UnitFact]
    public void GivenSyncOnWithLocalAccounts_WhenParsed_ThenRefusedNamingLocalAuth()
    {
        var result = FortunaOptions.Parse(Settings(
            ("FORTUNA_SYNC_ENABLED", "true"),
            ("FORTUNA_LOCAL_AUTH_ENABLED", "true")).GetValueOrDefault);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, error =>
            error.Contains("FORTUNA_SYNC_ENABLED", StringComparison.Ordinal) &&
            error.Contains("FORTUNA_LOCAL_AUTH_ENABLED", StringComparison.Ordinal));
    }

    [UnitFact]
    public void GivenSyncOnOnPostgreSql_WhenParsed_ThenValid()
    {
        var result = FortunaOptions.Parse(Settings(
            ("FORTUNA_SYNC_ENABLED", "true"),
            ("FORTUNA_SYNC_TOMBSTONE_DAYS", "30"),
            ("FORTUNA_SYNC_RECEIPT_DAYS", "10")).GetValueOrDefault);

        Assert.True(result.IsValid, string.Join("; ", result.Errors));
        Assert.True(result.Options.Sync.Enabled);
        Assert.Equal(30, result.Options.Sync.TombstoneDays);
        Assert.Equal(10, result.Options.Sync.ReceiptDays);
    }

    [UnitFact]
    public void GivenTombstoneDaysZero_WhenParsed_ThenRefused()
    {
        var result = FortunaOptions.Parse(Settings(
            ("FORTUNA_SYNC_ENABLED", "true"),
            ("FORTUNA_SYNC_TOMBSTONE_DAYS", "0")).GetValueOrDefault);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, error =>
            error.Contains("FORTUNA_SYNC_TOMBSTONE_DAYS", StringComparison.Ordinal));
    }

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
